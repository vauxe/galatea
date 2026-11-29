module Galatea.App.MilestoneFiveTuiTests

open Galatea.App.AvatarDirectorFixture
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
    ClientTransition.update 0L (ClientEvent.Act action) state |> fst

let private receive notification state =
    ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

let private observe now state tracker =
    AvatarDirectorFixture.observe now 0 0. 30. state tracker

let private palette = TerminalTheme.avatarPalette

let private interaction =
    AvatarInteraction.createCompanion CompanionOptions.defaults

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
                ((initial.conversations["main"])
                 |> ConversationState.bind ("main")
                 |> ConversationState.modelChoice (BindingChoice.Explicit current.binding.model)
                 |> ConversationState.providerChoice (BindingChoice.Explicit "test"))
            ) }

let private item id kind status text tool =
    ({ id = id
       label = id
       textContent = ClientText.ofString text
       source = ClientItemSource.Local
       state = status
       call = None
       turn = None
       record = None
       parts = []
       availability = None
       partCount = None
       fullText = Map.empty
       body = ClientItemBody.create kind text }
     |> ClientItem.toolIdentity (tool |> Option.map ToolIdentity.ofName))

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

    let add id color =
        let directory = Path.Combine(companions, id)
        Directory.CreateDirectory directory |> ignore
        use bitmap = new SKBitmap(32, 48, SKColorType.Rgba8888, SKAlphaType.Premul)
        use canvas = new SKCanvas(bitmap)
        canvas.Clear SKColors.Transparent
        use paint = new SKPaint(Color = color)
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
            add "deepseek" SKColors.Coral
            add "claude" SKColors.Coral

    member _.Root = root
    member _.Directory = companions

    member _.Add(id, ?color) =
        add id (defaultArg color SKColors.Coral)

    member _.Preferences = Path.Combine(root, "tui.json")

    interface IDisposable with
        member _.Dispose() = Directory.Delete(root, true)

let private companionState model =
    let snapshot = state false

    ClientConversations.change
        "main"
        (fun view -> (view |> ConversationState.modelChoice (BindingChoice.Explicit model)))
        snapshot

let private selectCompanion mode (snapshot: ClientSnapshot) =
    { snapshot with
        preferences =
            { snapshot.preferences with
                companion =
                    { snapshot.preferences.companion with
                        Mode = mode } } }

let private renderAsync (view: CompanionView) avatar snapshot width height =
    view.PublishScenario(width, height, avatar, snapshot)
    view.RenderBackdropReadyAsync(width, height, avatar, ignore, palette)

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

let private expectPlaceholder width height element =
    let cells = draw width height (Option.get element)
    let struct (struct (r, g, b), _) = TerminalTheme.stageColors palette

    for x, y in [ 0, 0; width / 2, height / 2; width - 1, height - 1 ] do
        Expect.equal cells[x, y].Text " " "placeholder is blank"
        Expect.equal cells[x, y].Style.Background (Rgb(r, g, b)) "placeholder uses the stage background"

let private changeRevision (packs: Packs) id =
    let manifest = Path.Combine(packs.Directory, id, "pack.json")
    File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("Fixture", "Updated fixture"))

let private elementBindings (element: Element) =
    let focus =
        { new IFocusControl with
            member _.FocusNext() = ()
            member _.FocusPrevious() = ()
            member _.FocusVertical _ = ()
            member _.FocusHorizontal _ = ()
            member _.Focus _ = () }

    let bindings = Bindings(focus)
    element.Configure |> List.iter (fun configure -> configure bindings)
    bindings

let private click column row bounds (bindings: Bindings) =
    bindings.Click.Value
        { Column = column
          Row = row
          LocalColumn = column - bounds.X
          LocalRow = row - bounds.Y
          Bounds = bounds
          Button = Left
          Modifiers = Modifiers.None
          ClickCount = 1 }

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
                                      { Mode = mode
                                        Display = display
                                        Color = color
                                        Emotes = false } }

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
                  [ """{"mode":"../escape"}"""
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
              let thinking, _ = observe 0. (state true) AvatarDirectorFixture.initial
              Expect.isTrue thinking.IsThinking "stepping"

              let shell =
                  ClientConversations.change
                      "main"
                      (fun view ->
                          { view with
                              shellRunning = Some "shell" })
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
                      [ item "a" ItemKind.Assistant ItemState.Streaming "a" None
                        item "b" ItemKind.Assistant ItemState.Streaming "b" None ]

              let input, _ = observe 0. simultaneous AvatarDirectorFixture.initial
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
                          AvatarDirectorFixture.initial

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
                              panel = Some(ClientPanel.create (PanelId 0L) "main" panel) }
                          AvatarDirectorFixture.initial

                  Expect.isTrue input.HasDestructiveConfirm "destructive confirmation"
          testCase "setup and destructive approval prompts are recognized"
          <| fun () ->
              let unconfigured =
                  { ClientState.create "/tmp" "draft" with
                      connected = true
                      conversationDefaults = Some SettingsFixtures.unconfigured }

              let setup, _ = observe 0. unconfigured AvatarDirectorFixture.initial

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
              Expect.equal (input.CacheAgeSeconds, repeated.CacheAgeSeconds) (Some 0., Some 1.) "compaction warms cache"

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
                  [ for i in 1..3 -> item (string i) ItemKind.Tool ItemState.Complete "old" (Some "read") ]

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
          testCase "omni palette gazes at workspace and quick setup is detected"
          <| fun () ->
              let browsing = state false |> act ClientAction.OpenOmniPalette
              let input, _ = observe 0. browsing AvatarDirectorFixture.initial
              Expect.isTrue input.IsBrowsingPanel "palette"
              Expect.isFalse input.IsTypingComposer "empty composer"
              let setup = state false |> act (ClientAction.OpenPanel PanelKind.QuickSetup)
              let input, _ = observe 0. setup AvatarDirectorFixture.initial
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

              let _, tracker = observe 0. snapshot AvatarDirectorFixture.initial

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
        [ testCase "only observed model work starts the cache clock and sending clears the cue"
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

              let accepted = sending |> receive (Notification.Accepted(id, "main", "next", 1L))
              Expect.isFalse accepted.sessions["main"].stepping "receipt arrives before stepping"
              Expect.isFalse (accepted.pending.ContainsKey id) "the send is acknowledged"
              let acknowledged, acceptedTracker = observe 244. accepted sent
              Expect.isNone acknowledged.CacheAgeSeconds "acknowledgement keeps the old cue clear"
              Expect.isNone acceptedTracker.LastModelActivityAt "the previous cache timestamp is cleared"
              let started, _ = observe 245. running acceptedTracker
              Expect.isNone started.CacheAgeSeconds "new live turn keeps the cue clear"

              let refused =
                  sending
                  |> receive (
                      Notification.Problem
                          { id = Some id
                            session = Some "main"
                            code = ProblemCode.Refused
                            text = "Message refused." }
                  )

              let rejected, _ = observe 244. refused sent
              Expect.isTrue rejected.HasError "the send was refused"
              Expect.equal rejected.CacheAgeSeconds (Some 242.) "a refusal preserves the cache age"

              let sharing =
                  ClientDrafts.beginMessage "main" "share" "shell output" (MessageOrigin.Shell "shell:share") finished
                  |> fst

              match sharing.pending["share"].request with
              | Request.Message { context_only = true } -> ()
              | request -> failtestf "Expected a context-only message, got %A" request

              let shared, sharingTracker = observe 243. sharing tracker
              Expect.equal shared.CacheAgeSeconds (Some 241.) "context-only sends keep showing the cache age"

              let receivedShare =
                  sharing |> receive (Notification.Accepted("share", "main", "shell-input", 1L))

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
                          Map.ofList
                              [ id,
                                { session stepping with
                                    session = id
                                    root = id } ] }
                  |> ClientConversations.change "main" ConversationState.unbind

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
              | [ { target = "main"
                    request = Request.Message { target = MessageTarget.Selector("main", _) } } ] -> ()
              | pending -> failtestf "Expected one selector-addressed message, got %A" pending

              let admission, _ = observe 242. sending tracker
              Expect.isNone admission.CacheAgeSeconds "submission clears the age before model work"
          testCase "posting to the active Channel clears the member's cache age"
          <| fun () ->
              let member_ =
                  { actor_kind = ChannelActorKind.Session
                    actor_id = "main"
                    handle = "agent"
                    muted = false
                    last_seen_seq = 0L
                    joined_at = 0L
                    state = Some SessionRunState.Running
                    question = None }

              let human =
                  { member_ with
                      actor_kind = ChannelActorKind.Human
                      actor_id = "human"
                      handle = "human"
                      state = None }

              let view =
                  { snapshot =
                      { channel_id = "channel"
                        kind = ChannelKind.Group
                        title = "Team"
                        ttl_budget = 10
                        coordinator = None
                        archived = false
                        created_at = 0L
                        updated_at = 0L
                        latest_seq = 0L
                        members = [ member_; human ] }
                    messages = Map.empty
                    streams = Map.empty
                    syncedThrough = 0L
                    historyRequest = None
                    sender = None }

              let running =
                  { state true with
                      active = ActiveSurface.Channel "channel"
                      channels = Map.ofList [ "channel", view ] }

              let _, tracker = observe 0. running AvatarDirectorFixture.initial

              let idleView =
                  { view with
                      snapshot =
                          { view.snapshot with
                              members =
                                  [ { member_ with
                                        state = Some SessionRunState.Idle }
                                    human ] } }

              let idle =
                  { settle running with
                      channels = Map.ofList [ "channel", idleView ] }

              let _, tracker = observe 1. idle tracker
              let cue, tracker = observe 242. idle tracker
              Expect.equal cue.CacheAgeSeconds (Some 241.) "the idle member's cache age is visible"

              let sending =
                  idle
                  |> act (ClientAction.InsertComposerText "hello")
                  |> act ClientAction.ComposerEnter

              let id =
                  match sending.pending |> Map.toList |> List.map (snd >> _.request) with
                  | [ Request.Channel(id, ChannelRequest.Post("channel", _, "hello")) ] -> id
                  | requests -> failtestf "Expected one post to the active Channel, got %A" requests

              let admission, tracker = observe 242. sending tracker
              Expect.isNone admission.CacheAgeSeconds "the pending post clears the age immediately"

              let acknowledged =
                  sending
                  |> receive (
                      Notification.Channel(
                          id,
                          ChannelReply.Posted
                              { channel_id = "channel"
                                seq = 1L
                                id = "post"
                                sender_kind = ChannelActorKind.Human
                                sender_id = "human"
                                session_id = None
                                handle = "human"
                                content = "hello"
                                mentions = []
                                created_at = 0L }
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
                          Notification.Problem
                              { id = Some id
                                session = Some "main"
                                code = ProblemCode.Refused
                                text = "The Session budget is spent." }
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

                  Expect.equal offline.sessions["main"].stepping wasStepping "disconnect retains the last Session"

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
                      ClientTransition.update 0L (ClientEvent.Received(Notification.Session(session false))) connected
                      |> fst

                  let idle, tracker = observe 601. refreshed tracker
                  Expect.isTrue tracker.Connected "fresh Session metadata resumes observation"
                  Expect.equal tracker.LastModelActivityAt (Some 1.) "the pre-outage timestamp is preserved"
                  Expect.equal idle.CacheAgeSeconds (Some 600.) "reconnect retains the real elapsed cache age"
                  Expect.equal idle.CompletedTurnRevision 0 "the idle baseline is not a completion"
          testCase "empty reconnect metadata keeps stale stepping offline"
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
                  |> List.find (fun (_, pending) -> pending.context = RequestContext.SessionMetadata)
                  |> fst

              let empty =
                  reconnecting
                  |> receive (Notification.Sessions(id, { entries = []; cursor = None }))

              Expect.isFalse (ClientState.hasPendingMetadata None empty) "the metadata request has retired"
              Expect.isEmpty empty.metadataRefresh "the refresh queue is empty"
              Expect.isTrue empty.sessions["main"].stepping "the previous Session still says stepping"
              let input, tracker = observe 4. empty tracker
              Expect.isFalse tracker.Connected "the Session is still stale"
              Expect.isFalse input.IsThinking "stale stepping cannot resume"
              Expect.equal input.CacheAgeSeconds (Some 3.) "the cache clock continues from the outage"
          testCase "idle reconnect metadata ignores old running calls and tracks new calls"
          <| fun () ->
              let task id =
                  HistoryResponseFixtures.task "main" id id "read" TaskRunState.Running

              let running = state true |> receive (Notification.Task(task "old"))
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
                  |> List.find (fun (_, pending) -> pending.context = RequestContext.SessionMetadata)
                  |> fst

              let refreshed =
                  reconnecting
                  |> receive (
                      Notification.Sessions(
                          id,
                          { entries =
                              [ { snapshot = session false
                                  activity = ""
                                  priority = 0L
                                  last_activity = 0L } ]
                            cursor = None }
                      )
                  )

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

              let newCall = refreshed |> receive (Notification.Task(task "new"))
              let activity, tracker = observe 6. newCall tracker
              Expect.isTrue activity.IsRunningTool "a new call is live"
              Expect.equal tracker.LastModelActivityAt (Some 6.) "new work refreshes the clock"

              let nextTurn = newCall |> receive (Notification.Session(session true))
              let input, tracker = observe 7. nextTurn tracker
              Expect.isTrue tracker.Stepping "a new turn is observed"
              Expect.isNone input.CacheAgeSeconds "the new turn keeps the cue clear"
          testCase "historical failures leave a sleeping character inactive"
          <| fun () ->
              let history =
                  [ item "failure" ItemKind.Tool ItemState.Failed "failed" (Some "read")
                    |> ordered 1L
                    item "refusal" ItemKind.Assistant ItemState.Refused "refused" None |> ordered 2L
                    item "notice" ItemKind.Notice ItemState.Complete "old failure notice" None
                    |> ordered 3L ]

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
                          ) }

              let tail =
                  item "tail" ItemKind.Assistant ItemState.Complete "before outage" None
                  |> ordered 4L

              let beforeOutage = empty |> withItems [ tail ]
              let _, previous = observe 0. beforeOutage AvatarDirectorFixture.initial
              let _, offline = observe 1. { beforeOutage with connected = false } previous

              let replay =
                  beforeOutage
                  |> withItems (tail :: (history |> List.mapi (fun i entry -> ordered (5L + int64 i) entry)))

              let loading =
                  beforeOutage
                  |> ClientConversations.change "main" (fun view ->
                      { view with
                          historyRequest = Some("history", None) })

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
                              [ { id = "image"
                                  path = "/tmp/image.png"
                                  label = "image.png" } ] })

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
          testCase "history caught up during a live turn cannot latch an error"
          <| fun () ->
              let idle =
                  state false
                  |> withItems [ item "old" ItemKind.User ItemState.Complete "old" None |> ordered 1L ]

              let _, tracker = observe 0. idle AvatarDirectorFixture.initial

              let running =
                  { idle with
                      sessions = idle.sessions.Add("main", session true) }

              let loading, _ =
                  ClientState.requestHistory
                      false
                      "main"
                      None
                      { ConversationQuery.empty with
                          after = Some 1L }
                      running

              let historyId = loading.conversations["main"].historyRequest |> Option.get |> fst
              let _, tracker = observe 1. loading tracker

              let historical =
                  HistoryResponseFixtures.notice "main" "historical" None 2L "Missed prior failure."

              let page = HistoryResponseFixtures.page [ historical ] [] None
              let replayed = loading |> receive (Notification.History(historyId, page))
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
                  observe 4. (replayed |> receive (Notification.Message live)) tracker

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
              let _, tracker = observe 0. (state true) AvatarDirectorFixture.initial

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
                  let _, tracker = observe 0. compacting AvatarDirectorFixture.initial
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
                  Expect.equal value.Emote EmoteOverlay.NoEmote "A provider waiting cue cannot leak" ]

let private companionTests =
    testList
        "companion"
        [ testCaseTask "input backdrop layouts preserve stage geometry without rasterizing"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use view = new CompanionView(Some packs.Directory, ignore)
                  let snapshot = state false
                  let avatar = interaction
                  view.PublishScenario(80, 24, avatar, snapshot)
                  let layout = view.LayoutBackdrop(80, 24, avatar, ignore) |> Option.get

                  Expect.equal
                      (view.CacheHits, view.CacheMisses)
                      (0L, 0L)
                      "layout before the first frame does not rasterize"

                  let! rendered = view.RenderBackdropReadyAsync(80, 24, avatar, ignore, palette)
                  let rendered = Option.get rendered

                  let before = view.CacheHits, view.CacheMisses

                  for hidden in [ false; true ] do
                      let layout =
                          view.LayoutBackdrop(80, 24, { avatar with uiHidden = hidden }, ignore)
                          |> Option.get

                      Expect.equal layout.Key rendered.Key "stage identity"
                      Expect.equal (UiMeasure.height layout 80) (UiMeasure.height rendered 80) "stage bounds"

                      match layout.Node with
                      | Canvas canvas -> Expect.equal canvas.Focusable hidden "current keyboard focus policy"
                      | _ -> failtest "the backdrop must remain a canvas"

                  Expect.equal layout.Key rendered.Key "first layout uses the same stage"

                  Expect.equal
                      (view.CacheHits, view.CacheMisses)
                      before
                      "repeated input preparation never invokes the renderer"
              }
          testCaseTask "auto matches models and explicit packs and off stay deterministic"
          <| fun () ->
              task {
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
                  Expect.isNone (view.NextCharacter off) "off has no shortcut"
                  let! stage = renderAsync view interaction off 80 24
                  Expect.isNone stage "off backdrop"
              }
          testCaseTask "next companion follows sorted healthy character IDs"
          <| fun () ->
              task {
                  use packs = new Packs(installed = false)
                  use view = new CompanionView(Some packs.Directory, ignore)

                  let next id =
                      view.NextCharacter(state false |> selectCompanion (CompanionMode.Character id))

                  let reload () =
                      view.SetPacks(CompanionCatalog.discover packs.Directory)

                  Expect.isNone (next "missing") "empty catalog has no shortcut"

                  for id in [ "off"; "auto"; "deepseek" ] do
                      packs.Add id

                  reload ()
                  Expect.equal (view.Packs |> List.map _.Id) [ "deepseek" ] "discovery rejects reserved IDs"
                  Expect.isNone (view.NextCharacter(state false)) "one Auto match does not overwrite Auto"
                  Expect.isNone (next "deepseek") "one selected pack cannot cycle"
                  Expect.equal (next "missing") (Some "deepseek") "missing selection can recover"

                  for id in [ "qwen"; "claude" ] do
                      packs.Add id

                  reload ()

                  Expect.equal
                      (view.NextCharacter(companionState "claude"))
                      (Some "deepseek")
                      "Auto uses its resolved ID"

                  for current, expected in
                      [ "claude", "deepseek"
                        "deepseek", "qwen"
                        "qwen", "claude"
                        "missing", "claude" ] do
                      Expect.equal (next current) (Some expected) "cycle and wrap in catalog order"
              }
          testCaseTask "character cycling excludes duplicate IDs that resolve to a faulted first pack"
          <| fun () ->
              task {
                  use packs = new Packs()
                  let original = Path.Combine(packs.Directory, "deepseek")
                  let duplicate = Path.Combine(packs.Directory, "duplicate")
                  Directory.Move(original, duplicate)
                  packs.Add "deepseek"
                  changeRevision packs "deepseek"
                  packs.Add "qwen"

                  let load folder =
                      CompanionPack.load (Path.Combine(packs.Directory, folder)) |> ok

                  let first, second = load "deepseek", load "duplicate"
                  let claude, qwen = load "claude", load "qwen"
                  use view = new CompanionView(None, ignore)
                  view.SetPacks([ claude; first; second; qwen ], [])

                  let choose id =
                      state false |> selectCompanion (CompanionMode.Character id)

                  Expect.equal (view.NextCharacter(choose "deepseek")) (Some "qwen") "duplicate IDs cycle once"
                  File.Delete(Path.Combine(original, "pose.png"))
                  let! broken = renderAsync view interaction (choose "deepseek") 80 24
                  Expect.isNone broken "the explicitly resolved first pack fails to render"
                  Expect.isSome (view.BeforeFrame()) "the first revision is faulted"
                  Expect.isNone (view.Resolve(choose "deepseek")) "explicit resolution still finds the first revision"
                  Expect.equal (view.NextCharacter(choose "claude")) (Some "qwen") "skip the unresolvable ID"
                  Expect.equal (view.NextCharacter(choose "qwen")) (Some "claude") "wrap past the unresolvable ID"

                  view.SetPacks([ claude; second; first; qwen ], [])
                  Expect.equal (view.Resolve(choose "deepseek")) (Some second) "the healthy first match is selectable"
                  Expect.equal (view.NextCharacter(choose "claude")) (Some "deepseek") "the ID becomes a candidate"
              }
          testCaseTask "a render failure from a moved directory cannot disable the rediscovered pack"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use renderer = new CompanionRenderer()
                  use release = new ManualResetEventSlim(false)
                  use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                  let started =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  let original = Path.Combine(packs.Directory, "deepseek")
                  let moved = Path.Combine(packs.Directory, "moved")

                  use view =
                      new CompanionView(
                          Some packs.Directory,
                          ignore,
                          renderFrame =
                              (fun request ->
                                  if request.Pack.RootDirectory = original then
                                      started.SetResult()

                                      if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                          failtest "old directory render was not released"

                                  renderer.Render request)
                      )

                  let snapshot = state false
                  let initial = view.Resolve snapshot |> Option.get
                  view.PublishScenario(80, 24, interaction, snapshot)
                  expectPlaceholder 80 24 (view.RenderBackdrop(80, 24, interaction, ignore, palette))

                  try
                      do! started.Task.WaitAsync lifetime.Token
                      Directory.Move(original, moved)
                      view.SetPacks(CompanionCatalog.discover packs.Directory)
                      let rediscovered = view.Resolve snapshot |> Option.get
                      Expect.equal rediscovered.RootDirectory moved "the pack now resolves at its new location"
                      Expect.equal rediscovered.AssetRevision initial.AssetRevision "moving preserves revision"
                      release.Set()
                      do! view.WaitForRenderAsync().WaitAsync lifetime.Token
                      Expect.isNone (view.BeforeFrame()) "the removed directory's failure is discarded"
                      Expect.equal (view.Resolve snapshot) (Some rediscovered) "the new location remains healthy"
                      let! stage = renderAsync view interaction snapshot 80 24
                      Expect.isSome stage "the new location renders"
                      Expect.isTrue (view.Poke(40, 12)) "the new frame supplies artwork and hit data"
                  finally
                      release.Set()
              }
          testCaseTask "2D coalesces streaming lips but presents blink, emotion, and silence immediately"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use renderer = new CompanionRenderer()
                  let requests = ConcurrentQueue<CompanionRenderRequest>()
                  let mutable timestamp = 0L

                  use view =
                      new CompanionView(
                          Some packs.Directory,
                          ignore,
                          getTimestamp = (fun () -> Interlocked.Read(&timestamp)),
                          renderFrame =
                              (fun request ->
                                  requests.Enqueue request
                                  renderer.Render request)
                      )

                  let idle = state false

                  let stream chunks pressure =
                      let current = idle.sessions["main"]

                      { idle with
                          director =
                              { idle.director with
                                  streamingChunks = chunks }
                          sessions =
                              idle.sessions.Add(
                                  "main",
                                  { current with
                                      context =
                                          { current.context with
                                              estimated_tokens = Some pressure } }
                              ) }
                      |> withItems [ item "stream" ItemKind.Assistant ItemState.Streaming "streaming" None ]

                  let check now avatar snapshot expectedLip expectedFace =
                      task {
                          Interlocked.Exchange(&timestamp, int64 (now * float Stopwatch.Frequency))
                          |> ignore

                          view.Publish(80, 24, avatar, snapshot)
                          Expect.equal view.Output.Value.Lip expectedLip "the director keeps its original lip cadence"
                          let before = requests.Count
                          let! _ = view.RenderBackdropReadyAsync(80, 24, avatar, ignore, palette)

                          let faces =
                              requests.ToArray() |> Array.skip before |> Array.map _.FaceKey |> Array.toList

                          Expect.equal faces (Option.toList expectedFace) $"2D face requests at %f{now}s"
                      }

                  let at now snapshot lip expected =
                      check now interaction snapshot lip expected

                  do! at 0. idle LipStep.Closed (Some "calm_open")
                  do! at 1. (stream 1 0L) LipStep.Small (Some "cheerful_lip_small")
                  do! at 1.04 (stream 2 0L) LipStep.Wide None
                  do! at 1.10 (stream 3 0L) LipStep.HappyOpen None
                  do! at 1.181 (stream 3 0L) LipStep.HappyOpen (Some "cheerful_lip_happy_open")
                  do! at 1.21 (stream 4 0L) LipStep.Closed None
                  do! at 1.23 idle LipStep.Closed (Some "cheerful_open")
                  do! at 1.25 (stream 1 0L) LipStep.Small (Some "cheerful_lip_small")

                  do! at 3.70 (stream 2 0L) LipStep.Wide (Some "cheerful_lip_wide")
                  do! at 3.75 (stream 3 0L) LipStep.HappyOpen None
                  do! at 3.801 (stream 4 0L) LipStep.Closed (Some "cheerful_half")
                  Expect.equal view.Output.Value.Blink BlinkPhase.HalfClosed "blink changes the face immediately"
                  do! at 4.02 (stream 4 900L) LipStep.Closed (Some "cheerful_open")
                  do! at 4.58 (stream 5 900L) LipStep.Small (Some "cheerful_lip_small")
                  do! at 4.64 (stream 6 900L) LipStep.Wide (Some "calm_lip_wide")
                  Expect.isTrue view.Output.Value.Speaking "emotion changes during the same stream"

                  let mono =
                      { interaction with
                          color = StageColor.Mono }

                  do! at 4.68 (stream 7 900L) LipStep.HappyOpen None
                  do! check 4.70 mono (stream 7 900L) LipStep.HappyOpen (Some "calm_lip_happy_open")
                  do! check 5.01 mono (stream 8 900L) LipStep.Closed (Some "calm_open")
                  do! check 5.02 mono (stream 9 900L) LipStep.Small None
                  do! check 5.35 interaction (stream 9 900L) LipStep.Small (Some "calm_lip_small")
                  do! check 5.371 interaction (stream 9 900L) LipStep.Closed (Some "calm_open")
                  Expect.isTrue view.Output.Value.Speaking "a quiet stream closes before it completes"

                  do! at 5.39 (stream 9 900L |> withItems []) LipStep.Closed None
                  do! at 5.40 (stream 4 900L) LipStep.Closed None
                  do! at 5.42 (stream 5 900L) LipStep.Small (Some "calm_lip_small")
              }
          for switchSession in [ true; false ] do
              testCaseTask (
                  if switchSession then
                      "switching streaming Sessions resets companion lip pacing"
                  else
                      "a chunk immediately reopens the companion mouth after a streaming pause"
              )
              <| fun () ->
                  task {
                      use packs = new Packs()
                      use renderer = new CompanionRenderer()
                      let faces = ConcurrentQueue<string>()
                      let mutable timestamp = 0L

                      use view =
                          new CompanionView(
                              Some packs.Directory,
                              ignore,
                              getTimestamp = (fun () -> Interlocked.Read(&timestamp)),
                              renderFrame =
                                  (fun request ->
                                      faces.Enqueue request.FaceKey
                                      renderer.Render request)
                          )

                      let stream chunks (snapshot: ClientSnapshot) =
                          { snapshot with
                              director =
                                  { snapshot.director with
                                      streamingChunks = chunks } }
                          |> ClientConversations.change
                              snapshot.active.target
                              (ConversationItems.put (item "stream" ItemKind.Assistant ItemState.Streaming "text" None))

                      let renderAt milliseconds snapshot face =
                          task {
                              Interlocked.Exchange(&timestamp, milliseconds * Stopwatch.Frequency / 1000L)
                              |> ignore

                              view.Publish(80, 24, interaction, snapshot)
                              let! _ = view.RenderBackdropReadyAsync(80, 24, interaction, ignore, palette)
                              Expect.isTrue view.Output.Value.Speaking "the director still observes streaming"
                              Expect.equal view.Output.Value.FaceKey face "the director selects the expected face"
                              Expect.sequenceEqual (faces.ToArray()) [ face ] "the face renders on this frame"
                              faces.Clear()
                          }

                      let first = stream 1 (state false)
                      do! renderAt 1000L first "cheerful_lip_small"

                      if switchSession then
                          do! renderAt 1020L (switchTo "other" false first |> stream 2) "cheerful_lip_wide"
                      else
                          do! renderAt 1351L first "cheerful_open"
                          do! renderAt 1360L (stream 2 first) "cheerful_lip_wide"
                  }
          for corrupt in [ false; true ] do
              testCaseTask (
                  if corrupt then
                      "corrupt uncached pose disables only its revision"
                  else
                      "deleted uncached pose degrades to native canvas with one notice"
              )
              <| fun () ->
                  task {
                      use packs = new Packs()
                      use view = new CompanionView(Some packs.Directory, ignore)
                      let snapshot = state false
                      let! natural = renderAsync view interaction snapshot 84 24
                      Expect.isSome natural "valid natural pose cached"
                      Expect.isTrue (view.Poke(42, 12)) "trigger proud pose"
                      view.PublishScenario(84, 24, interaction, snapshot)
                      Expect.equal view.Output.Value.Pose PoseSlot.Proud "uncached pose selected"
                      let path = Path.Combine(packs.Directory, "deepseek", "proud.png")
                      Directory.CreateDirectory(Path.Combine(packs.Directory, "broken")) |> ignore
                      view.SetPacks(CompanionCatalog.discover packs.Directory)

                      if corrupt then
                          File.WriteAllBytes(path, [| 1uy |])
                      else
                          File.Delete path

                      let! faulted = view.RenderBackdropReadyAsync(84, 24, interaction, ignore, palette)
                      Expect.isNone faulted "expected image failure returns native backdrop"

                      Expect.isFalse (view.Poke(42, 12)) "cached image cleared"
                      Expect.isFalse view.WakeupScheduled "fault cancels timers"
                      let notice = view.BeforeFrame() |> Option.get
                      Expect.stringContains notice "Companion disabled (deepseek):" "notice identifies pack"
                      Expect.isNone (view.BeforeFrame()) "notice is one-time"

                      match view.TakeDiscoveryWarningChange() with
                      | Some(CompanionDiscoveryWarning.Show warning) ->
                          Expect.stringContains warning "broken: " "discovery reports its own warning"
                      | other -> failtestf "Expected a discovery warning, got %A" other

                      let misses = view.CacheMisses
                      let! disabled = renderAsync view interaction snapshot 84 24
                      Expect.isNone disabled "faulted pack stays disabled"
                      Expect.equal view.CacheMisses misses "never retries faulted revision"
                      packs.Add "deepseek"
                      view.SetPacks(CompanionCatalog.discover packs.Directory)
                      Expect.isNone (view.Resolve snapshot) "same revision stays disabled after reload"

                      Expect.equal (view.NextCharacter snapshot) (Some "claude") "faulted Auto can recover"
                      Expect.isNone (view.NextCharacter(companionState "claude")) "cycling skips the faulted pack"

                      changeRevision packs "deepseek"
                      view.SetPacks(CompanionCatalog.discover packs.Directory)

                      Expect.equal
                          (view.NextCharacter(companionState "claude"))
                          (Some "deepseek")
                          "new revision can cycle"

                      let! recovered = renderAsync view interaction snapshot 84 24
                      Expect.isSome recovered "new revision renders"
                      Expect.isTrue (view.Poke(42, 12)) "new revision is pickable"
                      Expect.isNone (view.BeforeFrame()) "recovered revision has no notice"
                  }
          for remove in [ false; true ] do
              testCaseTask (
                  if remove then
                      "removing the displayed pack clears its frame before another pack is ready"
                  else
                      "revising the displayed pack clears its frame before its new revision is ready"
              )
              <| fun () ->
                  task {
                      use packs = new Packs()
                      use renderer = new CompanionRenderer()
                      use release = new ManualResetEventSlim(false)

                      let replacement =
                          TaskCompletionSource<CompanionRenderRequest>(
                              TaskCreationOptions.RunContinuationsAsynchronously
                          )

                      let mutable requests = 0

                      use view =
                          new CompanionView(
                              Some packs.Directory,
                              ignore,
                              renderFrame =
                                  (fun request ->
                                      requests <- requests + 1

                                      if requests = 2 then
                                          replacement.SetResult request

                                          if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                              failtest "replacement was not released"

                                      renderer.Render request)
                          )

                      let snapshot = state false

                      try
                          let! initial = renderAsync view interaction snapshot 80 24
                          Expect.isSome initial "original stage"
                          let original = view.Resolve(snapshot).Value

                          if remove then
                              Directory.Delete(Path.Combine(packs.Directory, original.Id), true)
                          else
                              changeRevision packs original.Id

                          view.SetPacks(CompanionCatalog.discover packs.Directory)
                          Expect.isFalse (view.Poke(40, 12)) "the removed revision loses its hit map immediately"

                          view.PublishScenario(80, 24, interaction, snapshot)
                          expectPlaceholder 80 24 (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                          let! request = replacement.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                          Expect.notEqual
                              request.Pack.AssetRevision
                              original.AssetRevision
                              "render uses the new revision"

                          Expect.equal request.Pack.Id (if remove then "claude" else original.Id) "selected pack"
                          release.Set()
                          do! view.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 5.)
                          Expect.isNone (view.BeforeFrame()) "accept the replacement"
                          Expect.isTrue (view.Poke(40, 12)) "replacement frame is pickable"
                      finally
                          release.Set()
                  }
          testCaseTask "rescanning retains the frame and pending request and switching retains only the visible art"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use renderer = new CompanionRenderer()
                  use releaseOld = new ManualResetEventSlim(false)
                  use releaseNew = new ManualResetEventSlim(false)

                  let oldStarted =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  let newStarted =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  let actions = ResizeArray<ClientAction>()

                  use view =
                      new CompanionView(
                          Some packs.Directory,
                          ignore,
                          renderFrame =
                              (fun request ->
                                  if request.Pack.Id = "claude" then
                                      newStarted.TrySetResult() |> ignore

                                      if not (releaseNew.Wait(TimeSpan.FromSeconds 5.)) then
                                          failtest "new character render was not released"
                                  elif request.Color = StageColor.Mono then
                                      oldStarted.TrySetResult() |> ignore

                                      if not (releaseOld.Wait(TimeSpan.FromSeconds 5.)) then
                                          failtest "old character render was not released"

                                  renderer.Render request)
                      )

                  let snapshot = state false

                  let mono =
                      { interaction with
                          color = StageColor.Mono }

                  let backdrop avatar =
                      view.RenderBackdrop(80, 24, avatar, actions.Add, palette) |> Option.get

                  let center element =
                      let cells = draw 80 24 element
                      cells[40, 12].Style.Background

                  try
                      let! initial = renderAsync view interaction snapshot 80 24
                      let original = center initial.Value
                      view.PublishScenario(80, 24, mono, snapshot)
                      let prior = backdrop mono
                      do! oldStarted.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                      let pending = view.WaitForRenderAsync()

                      view.SetPacks(CompanionCatalog.discover packs.Directory)
                      view.PublishScenario(80, 24, mono, snapshot)
                      Expect.equal (center (backdrop mono)) original "rescan keeps the original pixels"

                      Expect.isTrue
                          (obj.ReferenceEquals(view.WaitForRenderAsync(), pending))
                          "rescan preserves pending work"

                      Expect.isFalse pending.IsCompleted "the in-flight request remains pending"
                      Expect.isTrue (view.Poke(40, 12)) "rescan keeps current character picking"

                      let next = selectCompanion (CompanionMode.Character "claude") snapshot
                      view.PublishScenario(80, 24, mono, next)
                      let retained = backdrop mono
                      Expect.equal (center retained) original "old pixels stay visible across selection"
                      Expect.isFalse (view.Poke(40, 12)) "retained pixels cannot poke the new character"

                      let bounds =
                          { Rect.Empty with
                              Width = 80
                              Height = 24 }

                      let dispatch = ClientAction.FocusRegion FocusRegion.Composer
                      click 40 12 bounds (elementBindings retained)
                      Expect.sequenceEqual actions [ dispatch ] "old character is treated as backdrop"
                      actions.Clear()
                      click 40 12 bounds (elementBindings prior)

                      Expect.sequenceEqual
                          actions
                          [ dispatch ]
                          "a click held over the switch cannot poke the old character"

                      releaseOld.Set()
                      do! newStarted.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                      Expect.isNone (view.BeforeFrame()) "obsolete completion has no feedback"
                      Expect.equal (center (backdrop mono)) original "obsolete Mono frame is discarded"

                      releaseNew.Set()
                      do! view.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 5.)
                      let rendered = backdrop mono
                      Expect.notEqual (center rendered) original "current request replaces the retained frame"
                      Expect.isTrue (view.Poke(40, 12)) "new character is pickable"
                  finally
                      releaseOld.Set()
                      releaseNew.Set()
              }
          testCaseTask "switching conversations clears companion proud pose"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use view = new CompanionView(Some packs.Directory, ignore)
                  let snapshot = { state true with nowMs = 1000L }
                  let! _ = renderAsync view interaction snapshot 84 24

                  let done_ =
                      { settle snapshot with nowMs = 5000L }
                      |> withItems [ item "a" ItemKind.Assistant ItemState.Complete "done" None ]

                  view.PublishScenario(84, 24, interaction, done_)
                  Expect.equal view.Output.Value.Pose PoseSlot.Proud "A celebrates"
                  view.PublishScenario(84, 24, interaction, switchTo "other" false done_)

                  Expect.equal
                      (view.Output.Value.Pose, view.Output.Value.Emotion)
                      (PoseSlot.Natural, DirectorEmotion.Calm)
                      "idle B is clean"
              }
          testCaseTask "no implicit discovery and pack reload is explicit"
          <| fun () ->
              task {
                  use packs = new Packs(installed = false)
                  use view = new CompanionView(Some packs.Directory, ignore)
                  use isolated = new CompanionView(None, ignore)
                  let! stage = renderAsync view interaction (state false) 80 24
                  Expect.isNone stage "empty native canvas"
                  packs.Add "deepseek"
                  Expect.isNone (view.Resolve(state false)) "no implicit polling"
                  view.SetPacks(CompanionCatalog.discover packs.Directory)
                  Expect.equal (view.Resolve(state false) |> Option.map _.Id) (Some "deepseek") "reload"
                  Expect.isNone (isolated.Resolve(state false)) "no home probing"
              }
          testCaseTask "pack discovery reports changed sorted problems once and can report them after recovery"
          <| fun () ->
              task {
                  use packs = new Packs(installed = false)
                  use view = new CompanionView(None, ignore)
                  let first = Path.Combine(packs.Directory, "broken-a")
                  let second = Path.Combine(packs.Directory, "broken-b")

                  let discover () =
                      CompanionCatalog.discover packs.Directory

                  Directory.CreateDirectory first |> ignore
                  let catalog = discover ()
                  let detail = snd catalog |> List.exactlyOne
                  view.SetPacks catalog
                  view.SetPacks catalog
                  Expect.isNone (view.BeforeFrame()) "discovery produces no render failure"

                  Expect.equal
                      (view.TakeDiscoveryWarningChange())
                      (Some(CompanionDiscoveryWarning.Show detail))
                      "one problem shows its detail"

                  Expect.isNone (view.TakeDiscoveryWarningChange()) "warning is consumed"
                  view.SetPacks catalog
                  Expect.isNone (view.TakeDiscoveryWarningChange()) "the same catalog stays quiet"

                  Directory.CreateDirectory second |> ignore
                  let discovered, problems = discover ()

                  let summary =
                      Some(CompanionDiscoveryWarning.Show $"Companion packs skipped (2): %s{detail}")

                  view.SetPacks(discovered, List.rev problems)

                  Expect.equal
                      (view.TakeDiscoveryWarningChange())
                      summary
                      "changed problems show their count and first sorted detail"

                  view.SetPacks(discovered, problems)
                  Expect.isNone (view.TakeDiscoveryWarningChange()) "reordered problems stay quiet"

                  Directory.Delete first
                  Directory.Delete second
                  view.SetPacks(discover ())

                  Expect.equal
                      (view.TakeDiscoveryWarningChange())
                      (Some CompanionDiscoveryWarning.Clear)
                      "recovery clears the warning"

                  Expect.isNone (view.TakeDiscoveryWarningChange()) "recovery is reported once"

                  Directory.CreateDirectory first |> ignore
                  Directory.CreateDirectory second |> ignore
                  view.SetPacks(discover ())

                  Expect.equal
                      (view.TakeDiscoveryWarningChange())
                      summary
                      "the same problems can be reported again after recovery"

                  Expect.isNone (view.TakeDiscoveryWarningChange()) "recurring warning is consumed"

                  view.SetPacks([], [])
                  view.SetPacks(discovered, problems)

                  Expect.equal
                      (view.TakeDiscoveryWarningChange())
                      summary
                      "recovery between frames also resets deduplication"
              }
          for mode in CellDisplay.Ordered do
              testCaseTask $"renders %A{mode} with frosted scrims and caches"
              <| fun () ->
                  task {
                      use packs = new Packs()
                      use view = new CompanionView(Some packs.Directory, ignore)

                      let avatar =
                          AvatarInteraction.createCompanion
                              { CompanionOptions.defaults with
                                  Display = mode }

                      let snapshot = state false
                      let! element = renderAsync view avatar snapshot 80 24
                      let element = Option.get element
                      let cells = draw 80 24 element
                      Expect.equal (cells.Width, cells.Height) (80, 24) "viewport"

                      let shaded =
                          Ui.layers
                              [ Ui.layer element
                                Ui.layer (Ui.empty |> Ui.fill |> Ui.frostedScrim (Rgb(0uy, 0uy, 0uy)) 0.75) ]
                          |> draw 80 24

                      Expect.isTrue cells.Graphics.IsNone "cell output"
                      Expect.isTrue shaded.Graphics.IsNone "frosted cell output"

                      Expect.notEqual
                          shaded[40, 12].Style.Foreground
                          cells[40, 12].Style.Foreground
                          "scrim dims the character"

                      Expect.equal shaded[40, 12].Text cells[40, 12].Text "scrim preserves the glyph"
                      Expect.isFalse (view.Poke(0, 0)) "transparent cells remain unpickable"
                      Expect.isTrue (view.Poke(40, 12)) "visible art remains pickable"

                      view.PublishScenario(80, 24, avatar, snapshot)
                      let! _ = view.RenderBackdropReadyAsync(80, 24, avatar, ignore, palette)
                      let! _ = view.RenderBackdropReadyAsync(80, 24, avatar, ignore, palette)
                      Expect.isGreaterThan view.CacheHits 0L "same frame cached"
                  }
          for corrupt in [ false; true ] do
              testCaseTask $"glyph packaging failure is isolated to Chars (corrupt = %b{corrupt})"
              <| fun () ->
                  task {
                      use packs = new Packs()
                      let path = Path.Combine(packs.Root, "glyphs.bin")
                      Directory.CreateDirectory(Path.Combine(packs.Directory, "broken")) |> ignore

                      if corrupt then
                          File.WriteAllBytes(path, [| 0uy |])

                      let atlas = CompanionEncoder.atlas (fun () -> GlyphCatalog.read path)
                      use view = new CompanionView(Some packs.Directory, ignore, glyphAtlas = atlas)
                      let snapshot = state false
                      let! chars = renderAsync view interaction snapshot 80 24
                      Expect.isNone chars "Chars yields native backdrop"
                      let notice = view.BeforeFrame() |> Option.get
                      Expect.stringContains notice "Companion chars unavailable (glyphs.bin)" "packaging notice"

                      match view.TakeDiscoveryWarningChange() with
                      | Some(CompanionDiscoveryWarning.Show warning) ->
                          Expect.stringContains warning "broken: " "the discovery warning stays separate"
                      | other -> failtestf "Expected a discovery warning, got %A" other

                      Expect.isFalse (view.Poke(40, 12)) "no stale hit frame"
                      Expect.isFalse view.WakeupScheduled "unavailable Chars stops animation"
                      let! chars = renderAsync view interaction snapshot 80 24
                      Expect.isNone chars "Chars remains unavailable"
                      Expect.isNone (view.BeforeFrame()) "only one notice"

                      for mode in [ CellDisplay.Pixel; CellDisplay.Braille ] do
                          let avatar =
                              AvatarInteraction.createCompanion
                                  { CompanionOptions.defaults with
                                      Display = mode }

                          let! stage = renderAsync view avatar snapshot 80 24
                          Expect.isSome stage "same pack still renders"
                          Expect.isTrue (view.Poke(40, 12)) "same pack still responds to pokes"
                          Expect.isNone (view.BeforeFrame()) "other modes never consult the atlas"

                      let! chars = renderAsync view interaction snapshot 80 24
                      Expect.isNone chars "cycling back yields the native backdrop"
                      Expect.isFalse (view.Poke(40, 12)) "last successful frame is cleared"
                  }
          testCaseTask "Mono uses the palette foreground, falls back by backdrop polarity and invalidates the cache"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use view = new CompanionView(Some packs.Directory, ignore)

                  let avatar =
                      { AvatarInteraction.createCompanion
                            { CompanionOptions.defaults with
                                Display = CellDisplay.Braille } with
                          color = StageColor.Mono }

                  let snapshot = state false
                  let preferences = snapshot.preferences

                  let mono =
                      { preferences.companion with
                          Color = StageColor.Mono }

                  view.PublishScenario(
                      80,
                      24,
                      avatar,
                      { snapshot with
                          preferences = { preferences with companion = mono } }
                  )

                  let drawWith palette =
                      task {
                          let! stage = view.RenderBackdropReadyAsync(80, 24, avatar, ignore, palette)
                          return stage |> Option.get |> draw 80 24
                      }

                  for backdrop, ink in
                      [ Rgb(10uy, 15uy, 21uy), Rgb(0xE8uy, 0xF6uy, 0xF5uy)
                        Rgb(246uy, 240uy, 230uy), Rgb(0x10uy, 0x18uy, 0x1Buy) ] do
                      let theme =
                          { palette with
                              RecessedWell = backdrop
                              Foreground = Default }

                      let! fallback = drawWith theme
                      let! explicit = drawWith { theme with Foreground = ink }
                      Expect.equal fallback[40, 12] explicit[40, 12] "fallback matches palette-polarity ink"

                      let! changed =
                          drawWith
                              { theme with
                                  Foreground = Rgb(99uy, 155uy, 82uy) }

                      Expect.equal changed[40, 12].Text explicit[40, 12].Text "ink change preserves halftone"

                      Expect.notEqual
                          changed[40, 12].Style.Foreground
                          explicit[40, 12].Style.Foreground
                          "new theme ink misses the frame cache"
              }

          testCaseTask "reported cell pixels preserve the companion aspect ratio"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use view = new CompanionView(Some packs.Directory, ignore)

                  let widthAt cellWidth =
                      task {
                          view.ConfigureTerminal
                              { TerminalCapabilities.Unknown with
                                  CellPixels = Some(cellWidth, 16)
                                  KittyGraphics = true
                                  Sixel = true }

                          let! stage = renderAsync view interaction (state false) 100 30
                          let cells = stage |> Option.get |> draw 100 30

                          return
                              [ 0..99 ]
                              |> List.filter (fun x ->
                                  let cell = cells[x, 15]
                                  cell.Text <> " " || cell.Style.Background <> palette.RecessedWell)
                              |> List.length
                      }

                  let! narrow = widthAt 8
                  let! wide = widthAt 16
                  Expect.isGreaterThan wide 0 "the character is visible with wider cells"
                  Expect.isGreaterThan narrow wide "narrower cells need more columns"
                  Expect.isLessThanOrEqual (abs (narrow - wide * 2)) 2 "twice the pixel width needs half as many cells"
              }
          testCaseTask "opaque poke celebrates and transparent background does nothing"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use view = new CompanionView(Some packs.Directory, ignore)
                  let snapshot = state false
                  let! _ = renderAsync view interaction snapshot 80 24
                  Expect.isFalse (view.Poke(0, 0)) "transparent"
                  Expect.isTrue (view.Poke(40, 12)) "opaque"
                  view.PublishScenario(80, 24, interaction, snapshot)
                  Expect.equal view.Output.Value.Pose PoseSlot.Proud "poke"
                  Expect.equal view.Output.Value.Emotion DirectorEmotion.Cheerful "cheerful"
              }
          testCaseTask "sleeping companion wakes on opaque poke"
          <| fun () ->
              task {
                  use packs = new Packs()

                  use view =
                      new CompanionView(Some packs.Directory, ignore, inactivitySleepSeconds = 0.)

                  let snapshot = state false
                  let! _ = renderAsync view interaction snapshot 80 24
                  Expect.equal view.Output.Value.Pose PoseSlot.Doze "doze"
                  Expect.isFalse (view.Poke(0, 0)) "transparent"
                  Expect.isTrue (view.Poke(40, 12)) "opaque"
                  view.PublishScenario(80, 24, interaction, snapshot)
                  Expect.equal view.Output.Value.Pose PoseSlot.Proud "awake"
              }
          testCaseTask "oversized viewports yield and the same companion resumes after resize"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use view = new CompanionView(Some packs.Directory, ignore)
                  let snapshot = state false
                  let resize = renderAsync view interaction snapshot
                  let! active = resize 80 24
                  Expect.isSome active "companion is active"

                  for width, height in [ 1025, 24; 80, 1025; 513, 512 ] do
                      let! stage = resize width height
                      Expect.isNone stage "oversized viewport yields"
                      Expect.isFalse view.WakeupScheduled "no animation timer"
                      Expect.isNone (view.BeforeFrame()) "healthy pack has no fault notice"
                      let! restored = resize 80 24
                      Expect.isSome restored "same pack renders again without a reload"
              }

          testCaseTask "narrow viewports yield and PMX has precedence"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use view = new CompanionView(Some packs.Directory, ignore)

                  let! stage = renderAsync view interaction (state false) 20 8
                  Expect.isSome stage "minimum active viewport"

                  Expect.isTrue
                      (view.CanRenderBackdrop(47, 8, interaction))
                      "stage remains available at a supported size"

                  let! stale = view.RenderBackdropReadyAsync(47, 8, interaction, ignore, palette)
                  Expect.isNone stale "an earlier layout cannot supply the new backdrop"

                  for width, height in [ 19, 8; 20, 7; 10, 4 ] do
                      let! stage = renderAsync view interaction (state false) width height
                      Expect.isNone stage "native canvas"
                      Expect.isFalse view.WakeupScheduled "no animation timer"

                  let snapshot = state false

                  let pmx =
                      { Model = "/tmp/fixture.pmx"
                        Display = (AvatarDisplay.Cell CellDisplay.Chars)
                        Color = StageColor.Color }

                  let! companion =
                      renderAsync
                          view
                          interaction
                          { snapshot with
                              preferences =
                                  { snapshot.preferences with
                                      avatar = Some pmx } }
                          80
                          24

                  Expect.isNone companion "PMX wins"
              }
          testCaseTask "2D starts awake and keeps its pose and wakeup schedule across focus reports"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use view = new CompanionView(Some packs.Directory, ignore)
                  let snapshot = state false

                  view.PublishScenario(80, 24, interaction, snapshot)
                  let awake = view.Output.Value
                  Expect.equal awake.Pose PoseSlot.Natural "awake startup"

                  for focused in [ false; true ] do
                      view.PublishScenario(
                          80,
                          24,
                          interaction,
                          { snapshot with
                              windowFocused = focused }
                      )

                      Expect.equal view.Output.Value awake "focus leaves the current pose and transition time alone"
                      Expect.isTrue view.WakeupScheduled "idle wakeup stays scheduled"
              } ]

let private cadenceTests =
    testList
        "cadence"
        [ testCaseTask "companion discovery leaves the loop free and applies only the latest reload"
          <| fun () ->
              task {
                  use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                  use release = new ManualResetEventSlim(false)
                  use posted = new SemaphoreSlim(0)

                  let started =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  let actions = ConcurrentQueue<unit -> unit>()
                  let applied = ResizeArray<string list>()
                  let mutable calls = 0

                  let discovery =
                      TerminalClientRuntime.CompanionDiscovery(
                          (fun () ->
                              let call = Interlocked.Increment(&calls)

                              if call = 1 then
                                  started.SetResult()

                                  if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                      failtest "discovery was not released"

                              [], [ string call ]),
                          (fun action ->
                              task {
                                  actions.Enqueue action
                                  posted.Release() |> ignore
                              }),
                          (snd >> applied.Add),
                          lifetime.Token
                      )

                  try
                      discovery.Reload()
                      do! started.Task.WaitAsync lifetime.Token
                      discovery.Reload()
                      discovery.Reload()
                      Expect.isEmpty applied "reload returns while discovery is blocked"
                      release.Set()
                      do! posted.WaitAsync lifetime.Token
                      do! posted.WaitAsync lifetime.Token

                      for action in actions do
                          action ()

                      Expect.equal calls 2 "pending reloads coalesce"
                      Expect.equal (List.ofSeq applied) [ [ "2" ] ] "stale posted catalog cannot overwrite the latest"
                  finally
                      release.Set()
                      lifetime.Cancel()

                  do! discovery.Completion
              }
          testCaseTask "cold companion frames arrive off-loop and pending viewport requests coalesce"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use release = new ManualResetEventSlim(false)
                  use releaseLatest = new ManualResetEventSlim(false)
                  use renderer = new CompanionRenderer()
                  use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                  let started =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  let latestStarted =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  let requests = ConcurrentQueue<CompanionRenderRequest>()
                  let mutable invalidations = 0

                  use view =
                      new CompanionView(
                          Some packs.Directory,
                          (fun () -> Interlocked.Increment(&invalidations) |> ignore),
                          getTimestamp = (fun () -> 0L),
                          renderFrame =
                              (fun request ->
                                  requests.Enqueue request

                                  if requests.Count = 1 then
                                      started.SetResult()

                                      if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                          failtest "render was not released"

                                      raise (CompanionAtlasUnavailable "obsolete viewport")

                                  latestStarted.SetResult()

                                  if not (releaseLatest.Wait(TimeSpan.FromSeconds 5.)) then
                                      failtest "latest render was not released"

                                  renderer.Render request)
                      )

                  let snapshot = state false

                  let request width =
                      view.PublishScenario(width, 24, interaction, snapshot)
                      view.RenderBackdrop(width, 24, interaction, ignore, palette)

                  try
                      Expect.isNone
                          (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                          "viewport is unpublished"

                      expectPlaceholder 80 24 (request 80)
                      do! started.Task.WaitAsync lifetime.Token
                      expectPlaceholder 81 24 (request 81)
                      expectPlaceholder 80 24 (request 80)
                      release.Set()
                      do! latestStarted.Task.WaitAsync lifetime.Token

                      let first, latest =
                          match List.ofSeq requests with
                          | [ first; latest ] -> first, latest
                          | other -> failtestf "Expected only the first and newest renders, got %A" other

                      Expect.equal latest first "the newest request is structurally equal to the obsolete request"
                      Expect.isFalse (obj.ReferenceEquals(first, latest)) "the requests are distinct instances"
                      let idle = view.WaitForRenderAsync()
                      Expect.isFalse idle.IsCompleted "an obsolete failure cannot complete the latest request"
                      Expect.isNone (view.BeforeFrame()) "obsolete failure never reaches frame feedback"
                      releaseLatest.Set()
                      do! idle.WaitAsync lifetime.Token

                      Expect.isSome
                          (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                          "ready frame is delivered"

                      Expect.isTrue (view.Poke(40, 12)) "the latest frame supplies the hit map"
                      Expect.isNone (view.BeforeFrame()) "obsolete viewport failure is discarded"
                      Expect.isGreaterThan (Volatile.Read(&invalidations)) 0 "worker invalidates the UI"
                  finally
                      release.Set()
                      releaseLatest.Set()

                  do! (view :> IAsyncDisposable).DisposeAsync().AsTask()
                  let afterDispose = Volatile.Read(&invalidations)

                  Expect.isNone
                      (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                      "disposed view cannot enqueue work"

                  Expect.equal (Volatile.Read(&invalidations)) afterDispose "no callbacks after disposal"
              }
          testCaseTask "idle companion async disposal completes and is idempotent"
          <| fun () ->
              task {
                  let view = new CompanionView(None, ignore, discoverOnCreate = false)
                  let first = (view :> IAsyncDisposable).DisposeAsync().AsTask()
                  let second = (view :> IAsyncDisposable).DisposeAsync().AsTask()
                  Expect.isTrue (obj.ReferenceEquals(first, second)) "both callers await the same cleanup"
                  do! first.WaitAsync(TimeSpan.FromSeconds 5.)
                  do! second
                  do! (view :> IAsyncDisposable).DisposeAsync().AsTask()
              }
          testCaseTask "concurrent companion async disposal shares cleanup"
          <| fun () ->
              task {
                  use view = new CompanionView(None, ignore, discoverOnCreate = false)

                  let! disposals =
                      [| for _ in 1..8 -> Task.Run(fun () -> (view :> IAsyncDisposable).DisposeAsync()) |]
                      |> Task.WhenAll

                  let cleanup = disposals[0].AsTask()

                  for disposal in disposals do
                      Expect.isTrue (obj.ReferenceEquals(cleanup, disposal.AsTask())) "all callers share cleanup"

                  do! cleanup.WaitAsync(TimeSpan.FromSeconds 5.)
                  do! (view :> IAsyncDisposable).DisposeAsync().AsTask()
              }
          testCaseTask "companion async disposal propagates worker faults and cancels wakeups"
          <| fun () ->
              task {
                  use packs = new Packs()
                  let failure = InvalidOperationException "unexpected companion render failure"
                  use release = new ManualResetEventSlim(false)

                  let view =
                      new CompanionView(
                          Some packs.Directory,
                          ignore,
                          renderFrame =
                              (fun _ ->
                                  if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                      failtest "render was not released"

                                  raise failure)
                      )

                  let dispose () =
                      (view :> IAsyncDisposable).DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds 5.)

                  let exercise () =
                      task {
                          view.PublishScenario(80, 24, interaction, state false)
                          Expect.isTrue view.WakeupScheduled "a pending timer must be released"
                          view.RenderBackdrop(80, 24, interaction, ignore, palette) |> ignore
                          release.Set()

                          try
                              do! view.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 5.)
                              failtest "render should fail"
                          with :? InvalidOperationException as error ->
                              Expect.isTrue
                                  (obj.ReferenceEquals(error, failure))
                                  "original render failure reaches waiters"

                          for _ in 1..2 do
                              try
                                  do! dispose ()
                                  failtest "disposal should propagate the worker failure"
                              with :? InvalidOperationException as error ->
                                  Expect.isTrue
                                      (obj.ReferenceEquals(error, failure))
                                      "cleanup retains the original fault"

                          Expect.isFalse view.WakeupScheduled "faulted worker cleanup cancels its pending timer"
                      }

                  do!
                      Galatea.TestSupport.withAsyncCleanup exercise (fun () ->
                          task {
                              release.Set()

                              try
                                  do! dispose ()
                              with error when obj.ReferenceEquals(error, failure) ->
                                  ()
                          })
              }
          testCaseTask "companion disposal drains an in-flight cold render before releasing bitmaps"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use release = new ManualResetEventSlim(false)

                  let started =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  let atlas =
                      lazy
                          (started.SetResult()

                           if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                               failtest "cold atlas was not released"

                           CompanionEncoder.packagedAtlas.Value)

                  use view = new CompanionView(Some packs.Directory, ignore, glyphAtlas = atlas)

                  try
                      view.PublishScenario(80, 24, interaction, state false)
                      expectPlaceholder 80 24 (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                      do! started.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                      let disposal = (view :> IAsyncDisposable).DisposeAsync().AsTask()
                      Expect.isFalse disposal.IsCompleted "dispose waits for the active render"
                      release.Set()
                      do! disposal.WaitAsync(TimeSpan.FromSeconds 5.)

                      Expect.isNone
                          (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                          "drained view has no frame"
                  finally
                      release.Set()
              }
          testCaseTask "idle companion schedules isolated wakeups instead of a frame loop"
          <| fun () ->
              task {
                  use packs = new Packs()
                  let mutable invalidations = 0

                  use view =
                      new CompanionView(Some packs.Directory, fun () -> Interlocked.Increment(&invalidations) |> ignore)

                  view.PublishScenario(80, 24, interaction, state false)
                  do! Task.Delay 250
                  Expect.equal (Volatile.Read(&invalidations)) 0 "no frame tick before the first blink"
              }
          testCaseTask "the cache cue comes from a scheduled frame and leaves the status text unchanged"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use wakeups = new SemaphoreSlim(0)

                  use view =
                      new CompanionView(
                          Some packs.Directory,
                          (fun () -> wakeups.Release() |> ignore),
                          inactivitySleepSeconds = 2.
                      )

                  let snapshot =
                      state false
                      |> act (ClientAction.EnableCompanion CompanionOptions.defaults)
                      |> act (ClientAction.InsertComposerText "draft")

                  let datum () =
                      task {
                          let! backdrop =
                              view.RenderBackdropReadyAsync(84, 24, snapshot.interaction.avatar.Value, ignore, palette)

                          let cells =
                              TerminalClientView.render
                                  { columns = 84
                                    lines = 24
                                    palette = palette
                                    pulse = 0
                                    dispatch = ignore
                                    terminalLink = None
                                    nextCompanionDisplay = fun display -> display.Next
                                    nextCompanionCharacter = None
                                    renderAvatar = Some(fun _ _ _ -> backdrop |> Option.map (fun stage -> stage, None)) }
                                  snapshot
                              |> draw 84 24

                          return String.concat "" [ for col in 0..83 -> cells[col, 23].Text ]
                      }

                  let running =
                      { snapshot with
                          sessions = Map.ofList [ "main", session true ] }

                  view.PublishScenario(84, 24, interaction, running)
                  view.PublishScenario(84, 24, interaction, snapshot)
                  let! before = datum ()

                  use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 3.5)

                  while view.Output.Value.Emotion <> DirectorEmotion.Sleepy do
                      do! wakeups.WaitAsync deadline.Token
                      view.PublishScenario(84, 24, interaction, snapshot)

                  let cue = view.Output.Value

                  Expect.equal
                      (cue.Pose, cue.Emote, cue.Gaze)
                      (PoseSlot.Natural, EmoteOverlay.Sweatdrop, DirectorGaze.Composer)
                      "ambient warning while typing"

                  let! after = datum ()
                  Expect.equal after before "the character cue adds no countdown to the datum"
              }
          testCaseTask "closing a long-open panel starts a new idle interval and focus cannot wake sleep"
          <| fun () ->
              task {
                  use packs = new Packs()

                  let invalidated =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  use view =
                      new CompanionView(
                          Some packs.Directory,
                          (fun () -> invalidated.TrySetResult() |> ignore),
                          inactivitySleepSeconds = 0.3
                      )

                  let idle = state false
                  let panel = idle |> act ClientAction.OpenOmniPalette
                  view.PublishScenario(80, 24, interaction, panel)
                  do! Task.Delay 400
                  view.PublishScenario(80, 24, interaction, idle)
                  Expect.equal view.Output.Value.Pose PoseSlot.Natural "closing the panel starts the timer"
                  do! invalidated.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                  view.PublishScenario(80, 24, interaction, idle)
                  Expect.equal view.Output.Value.Pose PoseSlot.Doze "scheduled sleep after the renewed interval"

                  for focused in [ false; true ] do
                      view.PublishScenario(80, 24, interaction, { idle with windowFocused = focused })
                      Expect.equal view.Output.Value.Pose PoseSlot.Doze "focus cannot wake a sleeping character"

                  view.NotifyUserActivity()
                  view.PublishScenario(80, 24, interaction, idle)
                  Expect.equal view.Output.Value.Pose PoseSlot.Natural "application input wakes immediately"
              }
          for stop in [ "dispose"; "suspend"; "narrow" ] do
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

                      view.PublishScenario(80, 24, interaction, state false)
                      Expect.isTrue view.WakeupScheduled "deadline is armed"

                      match stop with
                      | "dispose" -> do! (view :> IAsyncDisposable).DisposeAsync().AsTask()
                      | "suspend" -> view.Suspend()
                      | _ ->
                          let! stage = renderAsync view interaction (state false) 19 24
                          Expect.isNone stage "native narrow canvas"

                      Expect.isFalse view.WakeupScheduled "deadline cancelled"
                      let afterStop = Volatile.Read(&invalidations)
                      do! Task.Delay 250
                      Expect.equal (Volatile.Read(&invalidations)) afterStop "no late callbacks"
                  }
          testCaseTask "diagnostics show selected pack and acting channels"
          <| fun () ->
              task {
                  use packs = new Packs()
                  use view = new CompanionView(Some packs.Directory, ignore)
                  let! _ = renderAsync view interaction (companionState "claude") 80 24
                  Expect.isNone (view.RenderDiagnostics(interaction, palette)) "hidden by default"

                  let overlay =
                      view.RenderDiagnostics({ interaction with diagnostics = true }, palette)
                      |> Option.get

                  let cells = draw 80 24 overlay

                  let text =
                      [ for row in 0..23 -> String.concat "" [ for col in 0..79 -> cells[col, row].Text ] ]
                      |> String.concat "\n"

                  Expect.stringContains text "claude" "pack"
                  Expect.stringContains text "cache" "cache diagnostics"
              } ]

type private Renderer(?settledFrames: SemaphoreSlim, ?firstFrameRelease: Task) =
    let requests = ConcurrentQueue<FrameRequest>()
    let mutable disposals = 0
    let mutable lateRequests = 0
    member _.Requests = requests.ToArray()
    member _.Disposals = Volatile.Read(&disposals)
    member _.LateRequests = Volatile.Read(&lateRequests)

    interface IAvatarRenderer with
        member _.Description = "synthetic"
        member _.IsSoftware = false
        member _.ModelHeight = 10.f
        member _.Pan(_, _, _, _, scene) = scene

        member _.Render(request, token) =
            task {
                if Volatile.Read(&disposals) > 0 then
                    Interlocked.Increment(&lateRequests) |> ignore

                requests.Enqueue request

                match firstFrameRelease with
                | Some release when requests.Count = 1 -> do! release.WaitAsync token
                | _ -> ()

                match settledFrames with
                | Some gate when request.IsSettledSleep -> do! gate.WaitAsync token
                | _ -> ()

                let frame = new CellFrame(request.Columns, request.Rows)

                for i in 0 .. request.Columns * request.Rows - 1 do
                    let offset = i * 5
                    frame.Buffer[offset] <- 0x20u
                    frame.Buffer[offset + 1] <- 0u
                    frame.Buffer[offset + 2] <- 0u
                    frame.Buffer[offset + 3] <- 0u
                    frame.Buffer[offset + 4] <- 0u

                return frame
            }

        member _.Dispose() =
            Interlocked.Increment(&disposals) |> ignore

let private parkedPmx display =
    testCaseTask (sprintf "%A settled sleep parks after acceptance, refreshes once, and wakes on input" display)
    <| fun () ->
        task {
            use settledFrames = new SemaphoreSlim(0)
            let renderer = new Renderer(settledFrames)

            let options =
                { Model = "/tmp/test.pmx"
                  Display = display
                  Color = StageColor.Color }

            let mutable invalidations = 0
            let mutable timestamp = 0L

            let advance seconds =
                Interlocked.Add(&timestamp, int64 (seconds * float Stopwatch.Frequency))
                |> ignore

            use view =
                new AvatarView(
                    options,
                    renderer,
                    (fun () -> Interlocked.Increment(&invalidations) |> ignore),
                    inactivitySleepSeconds = 1.5,
                    getTimestamp = (fun () -> Volatile.Read(&timestamp))
                )

            let snapshot = state false

            let avatar =
                { AvatarInteraction.create options with
                    diagnostics = true }

            let scrim =
                { Column = 0
                  Row = 0
                  Columns = 2
                  Rows = 2
                  Tint = struct (10uy, 20uy, 30uy)
                  Amount = 0.5 }

            let diagnosticsParked () =
                let overlay = view.RenderDiagnostics(avatar, palette) |> Option.get
                let cells = draw 80 24 overlay

                [ for row in 0..23 -> String.concat "" [ for col in 0..79 -> cells[col, row].Text ] ]
                |> List.exists (fun line -> line.Contains "parked (0 fps)")

            let assertQuiet () =
                task {
                    let frames = renderer.Requests.Length
                    let redraws = Volatile.Read(&invalidations)
                    do! Task.Delay 100
                    Expect.equal renderer.Requests.Length frames "no further render requests"
                    Expect.equal (Volatile.Read(&invalidations)) redraws "no further redraws"
                }

            let acceptSettled label =
                task {
                    view.BeforeFrame() |> ignore
                    Expect.isFalse (diagnosticsParked ()) "the settled request is in flight"
                    let redraws = Volatile.Read(&invalidations)
                    settledFrames.Release() |> ignore
                    do! waitFor label (fun () -> Volatile.Read(&invalidations) > redraws)
                    view.BeforeFrame() |> ignore
                    Expect.isTrue (diagnosticsParked ()) "the current settled frame has been accepted"
                    do! assertQuiet ()
                }

            view.PublishScenario(80, 24, avatar, snapshot, scrimsFollow = true)
            view.PublishScrims(80, 24, [ scrim ])
            view.Start()
            advance 2.

            do!
                waitFor "sleep ease-in" (fun () ->
                    renderer.Requests
                    |> Array.exists (fun request ->
                        request.State.Presence = AvatarPresence.Sleeping
                        && not request.IsSettledSleep
                        && request.MotionActive))

            advance 2.
            do! waitFor "settled request" (fun () -> renderer.Requests |> Array.exists _.IsSettledSleep)
            do! acceptSettled "settled completion"

            view.PublishScenario(81, 24, avatar, snapshot, scrimsFollow = true)
            view.PublishScenario(80, 24, avatar, snapshot, scrimsFollow = true)
            Expect.isTrue (diagnosticsParked ()) "returning to the accepted viewport keeps its scrims"
            view.PublishScrims(80, 24, [ scrim ])
            do! assertQuiet ()

            let settled = renderer.Requests |> Array.filter _.IsSettledSleep
            Expect.hasLength settled 1 "exactly one settled request before parking"
            Expect.equal (AvatarPresence.sleepWeight settled[0].State) 1.f "the final frame is fully asleep"

            let refresh (change: unit -> Task<unit>) label =
                task {
                    let before = renderer.Requests.Length
                    do! change ()
                    do! waitFor label (fun () -> renderer.Requests.Length > before)
                    do! acceptSettled label
                    let requests = renderer.Requests[before..]
                    Expect.hasLength requests 1 label
                    let request = requests[0]
                    Expect.isTrue request.IsSettledSleep "a presentation update keeps the avatar asleep"
                    Expect.equal request.State.Time settled[0].State.Time "refresh keeps the settled pose"
                    return request
                }

            let resizedScrim = { scrim with Column = 3 }

            let! resized =
                refresh
                    (fun () ->
                        task {
                            view.PublishScenario(81, 24, avatar, snapshot, scrimsFollow = true)
                            view.PublishScenario(81, 24, avatar, snapshot, scrimsFollow = true)
                            view.PublishScrims(80, 24, [ scrim ])
                            Expect.isFalse (diagnosticsParked ()) "resize is awaiting the matching scrims"
                            do! assertQuiet ()
                            view.PublishScrims(81, 24, [ resizedScrim ])
                        })
                    "one resize refresh"

            Expect.equal resized.Columns 81 "the refresh uses the new viewport"
            Expect.equal resized.Scrims [ resizedScrim ] "the refresh includes the resized layout's scrims"

            let monochrome = { avatar with color = StageColor.Mono }

            let! _ = refresh (fun () -> task { view.PublishScenario(81, 24, monochrome, snapshot) }) "visual refresh"

            let! _ = refresh (fun () -> task { view.PublishScrims(81, 24, [ scrim ]) }) "scrim refresh"
            let camera = AvatarInteraction.update (AvatarAction.Drag(24, 2, 1)) monochrome
            let! _ = refresh (fun () -> task { view.PublishScenario(81, 24, camera, snapshot) }) "camera refresh"

            view.PublishScenario(19, 24, camera, snapshot, scrimsFollow = true)
            Expect.isTrue (diagnosticsParked ()) "unsupported viewport parks immediately"
            do! assertQuiet ()

            let! restored =
                refresh
                    (fun () ->
                        task {
                            view.PublishScenario(
                                81,
                                24,
                                { camera with uiHidden = true },
                                snapshot,
                                scrimsFollow = true
                            )

                            view.PublishScrims(81, 24, [])
                        })
                    "restored viewport refresh"

            Expect.isEmpty restored.Scrims "empty scrims complete a hidden-UI resize"

            advance 25.
            let parkedAt = renderer.Requests.Length
            view.NotifyUserActivity()
            do! waitFor "wake from park" (fun () -> renderer.Requests.Length > parkedAt)
            let waking = renderer.Requests[parkedAt]
            Expect.equal waking.State.Presence AvatarPresence.Awake "input wakes"
            Expect.equal waking.State.PresenceFrom 1.f "wake starts from the settled blend"
            Expect.isTrue waking.MotionActive "wake uses active pacing"
            Expect.equal waking.State.PresenceStart settled[0].State.Time "wake starts at the parked pose time"
            Expect.equal waking.State.Time settled[0].State.Time "the first wake sample retains the parked phase"

            advance 1.3

            do!
                waitFor "calm again after waking" (fun () ->
                    let request = renderer.Requests |> Array.last
                    request.State.Presence = AvatarPresence.Awake && not request.MotionActive)

            let awake = renderer.Requests |> Array.last
            Expect.equal (AvatarPresence.sleepWeight awake.State) 0.f "wake finishes before calm pacing resumes"
        }

let private pmxTests =
    testList
        "PMX"
        [ parkedPmx AvatarDisplay.Kitty
          parkedPmx AvatarDisplay.Sixel
          testCaseTask "agent work resumes a parked avatar"
          <| fun () ->
              task {
                  let renderer = new Renderer()

                  let options =
                      { Model = "/tmp/test.pmx"
                        Display = AvatarDisplay.Cell CellDisplay.Chars
                        Color = StageColor.Color }

                  use view = new AvatarView(options, renderer, ignore, inactivitySleepSeconds = 0.2)
                  let avatar = AvatarInteraction.create options
                  view.PublishScenario(80, 24, avatar, state false)
                  view.Start()
                  do! waitFor "parked" (fun () -> renderer.Requests |> Array.exists _.IsSettledSleep)
                  let before = renderer.Requests.Length
                  view.PublishScenario(80, 24, avatar, state true)
                  do! waitFor "agent wake" (fun () -> renderer.Requests.Length > before)
                  let request = renderer.Requests[before]
                  Expect.equal request.State.Presence AvatarPresence.Awake "thinking wakes the avatar"
                  Expect.equal request.State.PresenceFrom 1.f "thinking wakes from the parked pose"
                  Expect.isTrue request.MotionActive "thinking requests active pacing"
              }
          testCaseTask "static composer gaze returns to calm pacing while camera motion and speech stay active"
          <| fun () ->
              task {
                  let renderer = new Renderer()

                  let options =
                      { Model = "/tmp/test.pmx"
                        Display = AvatarDisplay.Cell CellDisplay.Chars
                        Color = StageColor.Color }

                  use view = new AvatarView(options, renderer, ignore)
                  let avatar = AvatarInteraction.create options
                  let draft = state false |> act (ClientAction.InsertComposerText "draft")
                  view.PublishScenario(80, 24, avatar, draft)
                  view.Start()

                  do!
                      waitFor "composer gaze burst" (fun () ->
                          renderer.Requests
                          |> Array.exists (fun request -> request.State.Gaze.Y < 0.f && request.MotionActive))

                  do!
                      waitFor "calm while the draft remains" (fun () ->
                          renderer.Requests
                          |> Array.filter (fun request -> not request.MotionActive)
                          |> Array.length
                          >= 4)

                  let calm =
                      renderer.Requests |> Array.filter (fun request -> not request.MotionActive)

                  for previous, next in Array.pairwise calm do
                      Expect.isLessThan next.State.Gaze.Y 0.f "the gaze still points at the composer"
                      Expect.isGreaterThan (next.State.Time - previous.State.Time) 0.06 "calm submission cadence"

                  let camera = AvatarInteraction.update (AvatarAction.Drag(24, 2, 1)) avatar
                  view.PublishScenario(80, 24, camera, draft)

                  do!
                      waitFor "camera burst" (fun () ->
                          renderer.Requests
                          |> Array.exists (fun request ->
                              request.State.Yaw = camera.camera.yaw && request.MotionActive))

                  let streaming =
                      receive (Notification.Delta("main", None, false, "new tokens")) draft

                  view.PublishScenario(80, 24, camera, streaming)

                  do!
                      waitFor "speaking at the active cap" (fun () ->
                          renderer.Requests
                          |> Array.exists (fun request ->
                              request.State.SpeakingUntil > request.State.Time && request.MotionActive))
              }
          testCaseTask "thinking and errors use troubled with an uninterrupted clock across focus reports"
          <| fun () ->
              task {
                  use renderer = new Renderer()

                  let options =
                      { Model = "/tmp/test.pmx"
                        Display = (AvatarDisplay.Cell CellDisplay.Chars)
                        Color = StageColor.Color }

                  use view = new AvatarView(options, renderer, ignore)
                  let avatar = AvatarInteraction.create options
                  view.PublishScenario(80, 24, avatar, state true)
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
                  view.PublishScenario(80, 24, avatar, failed)

                  do!
                      waitFor "error notice is troubled" (fun () ->
                          renderer.Requests
                          |> Array.skip beforeError
                          |> Array.exists (fun r ->
                              r.State.Expression = Expression.Troubled
                              && r.State.Gaze = System.Numerics.Vector2.Zero
                              && r.State.Action <> Action.Nod))

                  for focused in [ false; true ] do
                      let previous = renderer.Requests |> Array.last
                      view.PublishScenario(80, 24, avatar, { failed with windowFocused = focused })

                      do!
                          waitFor "another animated frame with the same expression" (fun () ->
                              let current = renderer.Requests |> Array.last

                              current.State.Time > previous.State.Time
                              && current.State.Presence = AvatarPresence.Awake
                              && current.State.Expression = Expression.Troubled
                              && current.Animating)

              }
          testCaseTask "fatigue is continuous and substantial tool completion nods"
          <| fun () ->
              task {
                  use renderer = new Renderer()

                  let options =
                      { Model = "/tmp/test.pmx"
                        Display = (AvatarDisplay.Cell CellDisplay.Chars)
                        Color = StageColor.Color }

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

                  view.PublishScenario(80, 24, avatar, tired)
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

                  view.PublishScenario(80, 24, avatar, tools)

                  view.PublishScenario(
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
              }
          testCaseTask "PMX cache and inactivity deadlines elapse below the minimum viewport"
          <| fun () ->
              task {
                  let firstFrameRelease =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  use renderer = new Renderer(firstFrameRelease = firstFrameRelease.Task)

                  let options =
                      { Model = "/tmp/test.pmx"
                        Display = AvatarDisplay.Cell CellDisplay.Chars
                        Color = StageColor.Color }

                  let cacheCueMs = 300_000L
                  let asleepMs = 610_000L
                  let mutable elapsedMs = 0L
                  let mutable observeSecondHidden = false

                  let hiddenCapture =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  let secondHiddenCapture =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  use view =
                      new AvatarView(
                          options,
                          renderer,
                          ignore,
                          inactivitySleepSeconds = 600.,
                          getTimestamp =
                              (fun () ->
                                  let elapsed = Volatile.Read(&elapsedMs)

                                  if elapsed = cacheCueMs then
                                      hiddenCapture.TrySetResult() |> ignore

                                  if elapsed = asleepMs && Volatile.Read(&observeSecondHidden) then
                                      secondHiddenCapture.TrySetResult() |> ignore

                                  elapsed * Stopwatch.Frequency / 1000L)
                      )

                  let avatar = AvatarInteraction.create options
                  let running = AvatarDirectorBridge.advance 0L None (state true)
                  let idle = AvatarDirectorBridge.advance 0L (Some running) (state false)

                  let publishIdleAt elapsed width height =
                      Volatile.Write(&elapsedMs, elapsed)

                      // Cache age uses system ticks; express the same simulated interval in that clock's domain.
                      let origin = Environment.TickCount64 - elapsed

                      let director =
                          { idle.director with
                              lastModelActivityMs = idle.director.lastModelActivityMs |> Option.map ((+) origin) }

                      view.Publish(width, height, avatar, { idle with director = director })

                  view.Publish(80, 24, avatar, running)
                  publishIdleAt 0L 80 24
                  publishIdleAt 0L 19 5
                  Volatile.Write(&elapsedMs, cacheCueMs)
                  view.Start()

                  do! hiddenCapture.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                  Expect.isEmpty renderer.Requests "the unsupported viewport produces no render requests"
                  publishIdleAt cacheCueMs 80 24
                  do! waitFor "first restored frame" (fun () -> not (Array.isEmpty renderer.Requests))
                  let beforeHidden = renderer.Requests.Length
                  let first = renderer.Requests[0]
                  Expect.equal (first.Columns, first.Rows) (80, 24) "the first request uses the restored viewport"
                  let cue = first.State
                  Expect.equal cue.Presence AvatarPresence.Awake "the cache cue precedes inactivity sleep"
                  Expect.equal cue.Expression Expression.Troubled "cache age reached the warning while hidden"
                  Expect.isGreaterThanOrEqual cue.Fatigue 0.65f "the tired expression comes from the cache cue"

                  publishIdleAt cacheCueMs 19 5
                  publishIdleAt asleepMs 19 5

                  // The worker is still inside the first render, so its next capture reads the hidden viewport.
                  Volatile.Write(&observeSecondHidden, true)
                  firstFrameRelease.SetResult()
                  do! secondHiddenCapture.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                  Expect.equal renderer.Requests.Length beforeHidden "hidden interval produces no render requests"

                  publishIdleAt asleepMs 81 24

                  do!
                      waitFor "expanded viewport frame" (fun () ->
                          renderer.Requests |> Array.exists (fun r -> r.Columns = 81))

                  let restored = renderer.Requests |> Array.find (fun r -> r.Columns = 81)
                  Expect.equal renderer.Requests[beforeHidden] restored "the next request is for the restored viewport"
                  Expect.equal restored.State.Presence AvatarPresence.Sleeping "the first restored frame is asleep"
                  Expect.equal restored.State.Expression Expression.Neutral "the cache cue expired while hidden"
              } ]

let private hiddenInputTests =
    testList
        "hidden stage input"
        [ for pmx in [ false; true ] do
              testCaseTask (
                  if pmx then
                      "PMX consumes ordinary input and binds stage keys"
                  else
                      "2D consumes ordinary input and binds stage keys"
              )
              <| fun () ->
                  task {
                      use packs = new Packs()
                      use companion = new CompanionView(Some packs.Directory, ignore)
                      use renderer = new Renderer()

                      let options =
                          { Model = "/tmp/test.pmx"
                            Display = AvatarDisplay.Cell CellDisplay.Chars
                            Color = StageColor.Color }

                      use view = new AvatarView(options, renderer, ignore)

                      let avatar =
                          { (if pmx then
                                 AvatarInteraction.create options
                             else
                                 interaction) with
                              uiHidden = true }

                      let idle = state false

                      let hidden =
                          { idle with
                              interaction =
                                  { idle.interaction with
                                      avatar = Some avatar } }

                      let actions = ResizeArray<ClientAction>()

                      let! stage =
                          if pmx then
                              view.RenderBackdrop(80, 24, avatar, actions.Add, palette) |> Task.FromResult
                          else
                              task {
                                  companion.PublishScenario(80, 24, avatar, hidden)
                                  let! stage = companion.RenderBackdropReadyAsync(80, 24, avatar, actions.Add, palette)
                                  return Option.get stage
                              }

                      let focus =
                          { new IFocusControl with
                              member _.FocusNext() = ()
                              member _.FocusPrevious() = ()
                              member _.FocusVertical _ = ()
                              member _.FocusHorizontal _ = ()
                              member _.Focus _ = () }

                      let bindings = Bindings(focus)
                      stage.Configure |> List.iter (fun configure -> configure bindings)

                      let handle (input: string) =
                          actions.Clear()
                          let decoder = InputDecoder()

                          let decoded =
                              decoder.Feed(System.Text.Encoding.UTF8.GetBytes(input).AsSpan())
                              @ decoder.Flush()

                          for event in decoded do
                              match event with
                              | KeyInput press -> bindings.TryFind press |> Option.iter (fun run -> run ())
                              | TextInput text -> Expect.isTrue (bindings.Text.Value text) "stage consumes text"
                              | Paste text -> Expect.isTrue (bindings.Paste.Value text) "stage consumes paste"
                              | _ -> failtestf "Unexpected input %A" event

                          List.ofSeq actions

                      for input in
                          [ "typing"
                            " "
                            "\u001b[32u"
                            "\r"
                            "\u0010"
                            "\u001bp"
                            "\u001b[200~mcMC\u001b[201~" ] do
                          Expect.isEmpty (handle input) "ordinary input does not dispatch composer actions"

                      let display =
                          if pmx then
                              StagePreferenceEdit.CyclePmxDisplay
                          else
                              StagePreferenceEdit.SetCompanionDisplay CellDisplay.Pixel

                      for input in [ "m"; "M"; "\u001b[109u"; "\u001b[109;2u" ] do
                          Expect.equal (handle input) [ ClientAction.EditStagePreferences display ] "display"

                      for input in [ "c"; "C"; "\u001b[99u"; "\u001b[99;2u" ] do
                          Expect.equal
                              (handle input)
                              [ ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor ]
                              "color"

                      for input in [ "r"; "R"; "\u001b[114u"; "\u001b[114;2u" ] do
                          Expect.equal
                              (handle input)
                              (if pmx then
                                   [ ClientAction.Avatar AvatarAction.ResetCamera ]
                               else
                                   [])
                              "PMX reset only"

                      Expect.equal
                          (handle "\t")
                          (if pmx then
                               [ ClientAction.Avatar AvatarAction.CycleComposition ]
                           else
                               [])
                          "PMX keeps Tab view"

                      if pmx then
                          let fallback =
                              TerminalClientView.render
                                  { columns = 80
                                    lines = 24
                                    palette = palette
                                    pulse = 0
                                    dispatch = actions.Add



                                    terminalLink = None
                                    nextCompanionDisplay = fun display -> display.Next
                                    nextCompanionCharacter = None
                                    renderAvatar = None }
                                  hidden

                          let bindings = Bindings(focus)
                          fallback.Configure |> List.iter (fun configure -> configure bindings)

                          let binding key =
                              bindings.TryFind(KeyChord.tryParse key |> Option.get)

                          for key, action in
                              [ "Left", AvatarAction.Orbit(-0.15f, 0.f)
                                "Right", AvatarAction.Orbit(0.15f, 0.f)
                                "Up", AvatarAction.Orbit(0.f, 0.10f)
                                "Down", AvatarAction.Orbit(0.f, -0.10f)
                                "+", AvatarAction.Zoom 1.f
                                "-", AvatarAction.Zoom -1.f ] do
                              actions.Clear()
                              (binding key).Value()

                              Expect.sequenceEqual
                                  actions
                                  [ ClientAction.Avatar action ]
                                  "camera key works without a backdrop"

                          Expect.isNone (binding "Shift+Left") "pan needs the rendered backdrop"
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

                  let stage =
                      if pmx then
                          AvatarInteraction.create
                              { Model = "/tmp/test.pmx"
                                Display = (AvatarDisplay.Cell CellDisplay.Chars)
                                Color = StageColor.Color }
                      else
                          interaction

                  let snapshot =
                      { snapshot with
                          interaction =
                              { snapshot.interaction with
                                  avatar = Some { stage with uiHidden = true } } }

                  let actions = ResizeArray<ClientAction>()

                  let element =
                      TerminalClientView.render
                          { columns = 84
                            lines = 24
                            palette = palette
                            pulse = 0
                            dispatch = actions.Add



                            terminalLink = None
                            nextCompanionDisplay = fun display -> display.Next
                            nextCompanionCharacter = Some "claude"
                            renderAvatar = Some(fun _ _ _ -> Some(Ui.empty |> Ui.fill, None)) }
                          snapshot

                  let cells = draw 84 24 element
                  let text = String.concat "" [ for col in 0..83 -> cells[col, 23].Text ]
                  Expect.stringContains text "Esc show UI" "restore hint"
                  Expect.isFalse (text.Contains "Space pause") "manual pause is absent"
                  Expect.stringContains text "m display" "shared display"
                  Expect.stringContains text "c color" "both stages show the color shortcut"
                  Expect.equal (text.Contains "[Tab view]") pmx "PMX composition only"
                  Expect.equal (text.Contains "[Tab next]") (not pmx) "character selection belongs to 2D"
                  Expect.equal (text.Contains "[r reset]") pmx "PMX camera reset only"

                  let bounds =
                      { X = 0
                        Y = 0
                        Width = 84
                        Height = 24 }

                  let tree = UiLayout.arrange UiViewState.Empty "" element bounds bounds

                  let focus =
                      { new IFocusControl with
                          member _.FocusNext() = ()
                          member _.FocusPrevious() = ()
                          member _.FocusVertical _ = ()
                          member _.FocusHorizontal _ = ()
                          member _.Focus _ = () }

                  let restore = ClientAction.Avatar(AvatarAction.SetUiHidden false)

                  let display =
                      if pmx then
                          StagePreferenceEdit.CyclePmxDisplay
                      else
                          StagePreferenceEdit.SetCompanionDisplay CellDisplay.Pixel

                  for key, action in
                      [ yield "stage.restore", restore
                        yield "stage.display", ClientAction.EditStagePreferences display
                        yield "stage.color", ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor
                        if pmx then
                            yield "stage.view", ClientAction.Avatar AvatarAction.CycleComposition
                            yield "stage.reset", ClientAction.Avatar AvatarAction.ResetCamera
                        else
                            yield
                                "stage.next",
                                ClientAction.EditStagePreferences(StagePreferenceEdit.SetCompanionCharacter "claude") ] do
                      let node = UiLayout.tryFind (fun node -> node.Element.Key = key) tree |> Option.get
                      let hits = UiLayout.pathAt node.Bounds.X node.Bounds.Y tree |> Option.get
                      Expect.equal (List.last hits).Element.Key key "chip is the actual hit target"
                      let bindings = Bindings(focus, node.Bounds)
                      node.Element.Configure |> List.iter (fun configure -> configure bindings)
                      actions.Clear()

                      bindings.Click.Value
                          { Column = node.Bounds.X
                            Row = node.Bounds.Y
                            LocalColumn = 0
                            LocalRow = 0
                            Bounds = node.Bounds
                            Button = Left
                            Modifiers = Modifiers.None
                            ClickCount = 1 }

                      Expect.sequenceEqual actions [ action ] "each chip dispatches its own action"

                  let bindings = Bindings(focus)
                  element.Configure |> List.iter (fun configure -> configure bindings)

                  for chord, action in
                      [ "Esc", ClientAction.Escape
                        "Alt+V", ClientAction.Avatar AvatarAction.ToggleUiOverlay ] do
                      actions.Clear()
                      bindings.TryFind(KeyChord.tryParse chord |> Option.get).Value()
                      Expect.sequenceEqual actions [ action ] "restore key"
                      Expect.isFalse (act action snapshot).interaction.avatar.Value.uiHidden "restore leaves the stage"

          testCase "2D Tab stays bound in fallback and after the last chip is clipped"
          <| fun () ->
              let idle = state false

              let snapshot =
                  { idle with
                      interaction =
                          { idle.interaction with
                              avatar = Some { interaction with uiHidden = true } } }

              let actions = ResizeArray<ClientAction>()

              let next =
                  ClientAction.EditStagePreferences(StagePreferenceEdit.SetCompanionCharacter "claude")

              for width, backdrop, candidate, showNext in
                  [ 80, false, Some "claude", true
                    38, true, Some "claude", false
                    80, true, None, false
                    80, false, None, false ] do
                  let element =
                      TerminalClientView.render
                          { columns = width
                            lines = 24
                            palette = palette
                            terminalLink = None
                            pulse = 0
                            dispatch = actions.Add
                            nextCompanionDisplay = _.Next
                            nextCompanionCharacter = candidate
                            renderAvatar =
                              if backdrop then
                                  Some(fun _ _ _ -> Some(Ui.empty |> Ui.fill, None))
                              else
                                  None }
                          snapshot

                  let cells = draw width 24 element
                  let text = String.concat "" [ for col in 0 .. width - 1 -> cells[col, 23].Text ]
                  Expect.isTrue (text.Contains "[m display]" && text.Contains "[c color]") "earlier chips fit"
                  Expect.equal (text.Contains "[Tab next]") showNext "next chip follows the shared controls"

                  let decoder = InputDecoder()
                  let bindings = elementBindings element
                  actions.Clear()

                  for event in decoder.Feed([| 0x09uy |].AsSpan()) do
                      match event with
                      | KeyInput press -> bindings.TryFind press |> Option.iter (fun run -> run ())
                      | _ -> failtestf "Unexpected Tab event %A" event

                  Expect.sequenceEqual actions (candidate |> Option.map (fun _ -> next) |> Option.toList) "Tab action" ]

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
                          0L
                          (ClientEvent.Act(ClientAction.StepSetting(PanelField.Companion field, 1)))
                          snapshot

                  let id, updated =
                      effects
                      |> List.pick (function
                          | ClientEffect.SavePreferences(id, preferences) -> Some(id, preferences)
                          | _ -> None)

                  ClientPreferences.save packs.Preferences updated |> ok

                  snapshot <-
                      ClientTransition.update 0L (ClientEvent.PreferencesSaved(id, Ok())) pending
                      |> fst

                  Expect.equal (ClientPreferences.load packs.Preferences |> ok) snapshot.preferences "persisted"

              for expected in
                  [ CompanionMode.Character "claude"
                    CompanionMode.Character "deepseek"
                    CompanionMode.Off
                    CompanionMode.Auto ] do
                  step CompanionSettingField.Character
                  Expect.equal snapshot.preferences.companion.Mode expected "sorted cycle"

              for expected in [ CellDisplay.Pixel; CellDisplay.Braille; CellDisplay.Chars ] do
                  step CompanionSettingField.Display
                  Expect.equal snapshot.preferences.companion.Display expected "display cycle"

              for expected in [ StageColor.Mono; StageColor.Color ] do
                  step CompanionSettingField.Color
                  Expect.equal snapshot.preferences.companion.Color expected "color cycle"

                  Expect.equal snapshot.preferences.companion.Display CellDisplay.Chars "color leaves geometry alone"

              step CompanionSettingField.Emotes
              Expect.isFalse snapshot.preferences.companion.Emotes "emotes off" ]

let private journeys =
    testList
        "e2e"
        [ testCaseTask "discovery warnings allow sleep and clear only their own progress after recovery"
          <| fun () ->
              task {
                  use packs = new Packs()
                  ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok
                  let broken = Path.Combine(packs.Directory, "broken")
                  Directory.CreateDirectory broken |> ignore
                  let terminal = TestPresentation(width = 84, height = 24)
                  use peer = new ClientConnectionFixture()
                  use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                  use reconnect = new SemaphoreSlim(0, 1)
                  use changed = new SemaphoreSlim(0, 1)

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
                          (fun _ _ -> failtest "PMX is disabled")
                      )

                  owner.Start()
                  owner.LoadPreferences()
                  let ui = owner.CreateUi TerminalClientView.prepare

                  let recovered =
                      TaskCompletionSource<ClientFeedback>(TaskCreationOptions.RunContinuationsAsynchronously)

                  ui.FrameCompleted <-
                      fun _ ->
                          let snapshot = owner.State

                          if List.contains "qwen" snapshot.companionPacks then
                              recovered.TrySetResult snapshot.feedback |> ignore

                  owner.Attach(ui, terminal.Attach)
                  let running = owner.Run(ui, owner.Receive())

                  let reload () =
                      task {
                          let! accepted =
                              ui.PostAsync((fun () -> owner.Act ClientAction.ReloadSettings), lifetime.Token)

                          Expect.isTrue accepted "client accepts the rescan"
                      }

                  let exercise () =
                      task {
                          do! terminal.WaitFor("broken:", lifetime.Token)
                          let snapshot = owner.State
                          let warning = snapshot.feedback.progress |> Option.get
                          Expect.equal warning.severity NoticeSeverity.Attention "discovery is attention"
                          Expect.isEmpty snapshot.feedback.conditions "discovery raises no condition"
                          let input = AvatarDirectorBridge.observe 301000L 301. 0 301. 300. snapshot
                          Expect.isFalse input.HasError "the director sees a healthy session"
                          let output, _ = AvatarDirector.step input AvatarDirector.initial
                          Expect.equal output.Pose PoseSlot.Doze "the warning does not prevent inactivity sleep"

                          Directory.Delete broken
                          do! reload ()

                          do!
                              waitFor "recovery clears discovery progress" (fun () ->
                                  owner.State.feedback.progress.IsNone)

                          Directory.CreateDirectory broken |> ignore
                          do! reload ()

                          do!
                              waitFor "the warning is reported again" (fun () ->
                                  owner.State.feedback.progress = Some warning)

                          let! accepted =
                              ui.PostAsync(
                                  (fun () -> owner.Act(ClientAction.Progress "Other progress")),
                                  lifetime.Token
                              )

                          Expect.isTrue accepted "client accepts independent progress"
                          Directory.Delete broken
                          packs.Add "qwen"
                          do! reload ()
                          let! feedback = recovered.Task.WaitAsync lifetime.Token
                          Expect.equal feedback.transient (Some "Other progress") "recovery preserves newer progress"
                      }

                  let cleanup () =
                      task {
                          lifetime.Cancel()
                          do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                      }

                  do! Galatea.TestSupport.withAsyncCleanup exercise cleanup
              }
          testCaseTask "hidden stage can switch before the first frame and click to wrap once ready"
          <| fun () ->
              task {
                  use packs = new Packs()
                  packs.Add("claude", SKColors.MediumSeaGreen)
                  ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok
                  let terminal = TestPresentation(width = 84, height = 24)
                  use peer = new ClientConnectionFixture()
                  use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                  use reconnect = new SemaphoreSlim(0, 1)
                  use changed = new SemaphoreSlim(0, 1)
                  use release = new ManualResetEventSlim(false)

                  let started =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  let atlas =
                      lazy
                          (started.SetResult()

                           if not (release.Wait(TimeSpan.FromSeconds 10.)) then
                               failtest "atlas was not released"

                           CompanionEncoder.packagedAtlas.Value)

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
                          (fun _ _ -> failtest "PMX is disabled"),
                          companionGlyphAtlas = atlas
                      )

                  owner.Start()
                  owner.LoadPreferences()
                  let ui = owner.CreateUi TerminalClientView.prepare
                  owner.Attach(ui, terminal.Attach)
                  let running = owner.Run(ui, owner.Receive())

                  let waitForCharacter id =
                      task {
                          do! waitFor $"selected character %s{id}" (fun () -> owner.State.companionCharacter = Some id)

                          Expect.equal
                              (ClientPreferences.load packs.Preferences |> ok).companion.Mode
                              (CompanionMode.Character id)
                              "character selection persisted"
                      }

                  let waitForArtwork id color =
                      waitFor $"ready artwork for %s{id}" (fun () ->
                          terminal.Cell(42, 12)
                          |> Option.exists (fun cell -> cell.Background = Nullable color))

                  let exercise () =
                      task {
                          do! started.Task.WaitAsync lifetime.Token
                          let! _ = terminal.WaitForBounds(AvatarControl.Stage.key, lifetime.Token)
                          terminal.Push "\u001bv"
                          do! terminal.WaitFor("[Tab next]", lifetime.Token)
                          do! terminal.WaitForFocusedMetric(AvatarControl.Stage.key, lifetime.Token)

                          let cell = terminal.Cell(42, 12).Value
                          let struct (struct (r, g, b), _) = TerminalTheme.stageColors palette
                          Expect.equal cell.Text " " "cold companion stage has no art"
                          Expect.equal cell.Background (Nullable(TestColor.FromRgb(r, g, b))) "cold stage uses RGB"
                          terminal.Push "\t"
                          do! waitForCharacter "claude"
                          release.Set()

                          do! waitForArtwork "claude" (TestColor.FromRgb(60uy, 179uy, 113uy))

                          let! chip = terminal.WaitForBounds("stage.next", lifetime.Token)
                          let x, y = chip.X + 1, chip.Y + 1
                          terminal.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
                          do! waitForCharacter "deepseek"
                          do! waitForArtwork "deepseek" (TestColor.FromRgb(255uy, 127uy, 80uy))
                          Expect.isTrue owner.State.interaction.avatar.Value.uiHidden "switches preserve hidden UI"
                      }

                  let cleanup () =
                      task {
                          release.Set()
                          lifetime.Cancel()
                          do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                      }

                  do! Galatea.TestSupport.withAsyncCleanup exercise cleanup
              }
          testCaseTask "runtime joins remaining tasks when companion disposal faults"
          <| fun () ->
              task {
                  use packs = new Packs()
                  ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok
                  let terminal = TestPresentation(width = 84, height = 24)
                  use peer = new ClientConnectionFixture()
                  use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                  use reconnect = new SemaphoreSlim(0, 1)
                  use changed = new SemaphoreSlim(0, 1)
                  let failure = InvalidOperationException "unexpected companion atlas failure"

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
                          (fun _ _ -> failtest "PMX is disabled"),
                          companionGlyphAtlas = lazy (raise failure)
                      )

                  owner.Start()
                  owner.LoadPreferences()
                  let ui = owner.CreateUi TerminalClientView.prepare
                  owner.Attach(ui, terminal.Attach)
                  owner.CreatePulseClock()
                  let mutable joined = false

                  let receive =
                      task {
                          try
                              do! Task.Delay(Timeout.Infinite, lifetime.Token)
                          finally
                              joined <- true
                      }

                  try
                      do! owner.Run(ui, receive).WaitAsync(TimeSpan.FromSeconds 5.)
                      failtest "runtime should report the render failure"
                  with :? InvalidOperationException as error ->
                      Expect.isTrue (obj.ReferenceEquals(error, failure)) "runtime retains the original fault"

                  Expect.isTrue lifetime.IsCancellationRequested "shutdown cancels the runtime lifetime"
                  Expect.isTrue joined "remaining owned tasks finish before shutdown reports the fault"
                  Expect.isTrue receive.IsCompleted "the receive task is joined"
              }
          testCaseTask "hidden Braille survives a failed Chars atlas and cycles to Pixel"
          <| fun () ->
              task {
                  use packs = new Packs()
                  let defaults = ClientPreferences.defaults

                  let preferences =
                      { defaults with
                          companion =
                              { defaults.companion with
                                  Display = CellDisplay.Braille } }

                  ClientPreferences.save packs.Preferences preferences |> ok
                  let terminal = TestPresentation(width = 84, height = 24)
                  use peer = new ClientConnectionFixture()
                  use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                  use reconnect = new SemaphoreSlim(0, 1)
                  use changed = new SemaphoreSlim(0, 1)

                  let brokenAtlas =
                      CompanionEncoder.atlas (fun () -> GlyphCatalog.read (Path.Combine(packs.Root, "missing.bin")))

                  let firstNativePalette =
                      TaskCompletionSource<TerminalPalette>(TaskCreationOptions.RunContinuationsAsynchronously)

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
                          (fun _ _ -> failtest "PMX is disabled"),
                          companionGlyphAtlas = brokenAtlas
                      )

                  let avatarIs display hidden (snapshot: ClientSnapshot) =
                      snapshot.interaction.avatar
                      |> Option.exists (fun interaction ->
                          interaction.display = StageDisplay.Companion display
                          && interaction.uiHidden = hidden)

                  let render (inputs: TerminalClientView.FrameInputs) snapshot =
                      if inputs.renderAvatar.IsNone && avatarIs CellDisplay.Chars true snapshot then
                          firstNativePalette.TrySetResult inputs.palette |> ignore

                      TerminalClientView.prepare inputs snapshot

                  owner.Start()
                  owner.LoadPreferences()
                  let ui = owner.CreateUi render
                  owner.Attach(ui, terminal.Attach)
                  let running = owner.Run(ui, owner.Receive())

                  let exercise () =
                      task {
                          let! _ = terminal.WaitForBounds(AvatarControl.Stage.key, lifetime.Token)
                          terminal.Push "\u001bv"
                          do! terminal.WaitForFocusedMetric(AvatarControl.Stage.key, lifetime.Token)
                          terminal.Push "m"
                          do! terminal.WaitFor("Companion chars unavailable", lifetime.Token)
                          do! terminal.WaitForFocusedMetric(AvatarControl.Stage.key, lifetime.Token)

                          Expect.isTrue
                              (avatarIs CellDisplay.Chars true owner.State)
                              "atlas failure preserves the hidden stage"

                          Expect.isTrue (terminal.ScreenContains "[Esc show UI]") "restore remains visible"

                          Expect.equal
                              (ClientPreferences.load packs.Preferences |> ok).companion.Display
                              CellDisplay.Chars
                              "failed atlas leaves the saved Chars choice"

                          let! actual = firstNativePalette.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                          Expect.equal
                              actual
                              (TerminalTheme.createForBackground None)
                              "the first fallback uses the native palette"

                          terminal.Push "m"

                          do!
                              waitFor "Pixel selected with UI hidden" (fun () ->
                                  avatarIs CellDisplay.Pixel true owner.State)

                          do! terminal.WaitForFocusedMetric(AvatarControl.Stage.key, lifetime.Token)

                          Expect.equal
                              (ClientPreferences.load packs.Preferences |> ok).companion.Display
                              CellDisplay.Pixel
                              "working fallback persisted"

                          terminal.Push "m"

                          do!
                              waitFor "Braille remains available" (fun () ->
                                  avatarIs CellDisplay.Braille true owner.State)

                          Expect.equal
                              (ClientPreferences.load packs.Preferences |> ok).companion.Display
                              CellDisplay.Braille
                              "display cycles between working modes"
                      }

                  let cleanup () =
                      task {
                          lifetime.Cancel()
                          do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                      }

                  do! Galatea.TestSupport.withAsyncCleanup exercise cleanup
              }
          testCaseTask "uncached image failure reaches the runtime notice and native canvas"
          <| fun () ->
              task {
                  use packs = new Packs()
                  Directory.CreateDirectory(Path.Combine(packs.Directory, "broken")) |> ignore

                  ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok

                  let terminal = TestPresentation(width = 84, height = 24)
                  use peer = new ClientConnectionFixture()
                  use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                  use reconnect = new SemaphoreSlim(0, 1)
                  use changed = new SemaphoreSlim(0, 1)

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
                          (fun _ _ -> failtest "PMX is disabled")
                      )

                  owner.Start()
                  owner.LoadPreferences()
                  let ui = owner.CreateUi TerminalClientView.prepare
                  owner.Attach(ui, terminal.Attach)
                  let running = owner.Run(ui, owner.Receive())

                  let exercise () =
                      task {
                          do! terminal.WaitFor("broken:", lifetime.Token)
                          let! _ = terminal.WaitForBounds(AvatarControl.Stage.key, lifetime.Token)
                          terminal.Push "\u001bv"
                          do! terminal.WaitFor("[m display]", lifetime.Token)

                          do!
                              waitFor "pickable character before deleting a pose" (fun () ->
                                  terminal.Cell(42, 12)
                                  |> Option.exists (fun cell ->
                                      cell.Background = Nullable(TestColor.FromRgb(255uy, 127uy, 80uy))))

                          File.Delete(Path.Combine(packs.Directory, "deepseek", "proud.png"))
                          terminal.Push "\u001b[<0;43;13M\u001b[<0;43;13m"
                          do! terminal.WaitFor("Companion disabled (deepseek):", lifetime.Token)

                          let failed = AvatarDirectorBridge.observe 0L 0. 0 0. 300. owner.State
                          Expect.isTrue failed.HasError "the render failure reaches the director"

                          Expect.isFalse
                              (terminal.ScreenContains "Message Galatea")
                              "the asset failure keeps viewing mode"

                          let cell = terminal.Cell(42, 12) |> Option.get

                          Expect.notEqual
                              cell.Background
                              (Nullable(TestColor.FromRgb(255uy, 127uy, 80uy)))
                              "native canvas replaces cached companion"

                          do! terminal.WaitFor("[Tab next]", lifetime.Token)
                          terminal.Push "\t"

                          do!
                              waitFor "fallback Tab persists a healthy pack" (fun () ->
                                  let preferences = ClientPreferences.load packs.Preferences |> ok
                                  preferences.companion.Mode = CompanionMode.Character "claude")

                          do!
                              waitFor "healthy character replaces the fallback" (fun () ->
                                  terminal.Cell(42, 12)
                                  |> Option.exists (fun cell ->
                                      cell.Background = Nullable(TestColor.FromRgb(255uy, 127uy, 80uy))))

                          let recovered = owner.State
                          Expect.isEmpty recovered.feedback.conditions "Tab clears the previous render failure"
                          let input = AvatarDirectorBridge.observe 0L 0. 0 0. 300. recovered
                          Expect.isFalse input.HasError "the healthy character sees no error"

                          do! terminal.WaitForNoBounds("stage.next", lifetime.Token)
                          let! restore = terminal.WaitForBounds("stage.restore", lifetime.Token)
                          let x, y = restore.X + 1, restore.Y + 1
                          terminal.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
                          do! terminal.WaitForFocusedRegion("composer", lifetime.Token)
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
                  let ui = owner.CreateUi TerminalClientView.prepare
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
                          do! terminal.WaitFor("[m display]", lifetime.Token)

                          for round in 1..2 do
                              do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden false)))
                              do! choose model

                              do!
                                  waitFor "PMX rendering" (fun () ->
                                      renderers.Count = round
                                      && (renderers.ToArray() |> Array.item (round - 1)).Requests.Length > 0)

                              do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden true)))
                              do! terminal.WaitFor("[Tab view]", lifetime.Token)

                              do!
                                  waitFor "PMX stage replaces companion color" (fun () ->
                                      terminal.Cell(42, 12)
                                      |> Option.exists (fun cell ->
                                          cell.Background = Nullable(TestColor.FromRgb(0uy, 0uy, 0uy))))

                              do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden false)))
                              do! choose ""

                              do!
                                  waitFor "PMX released" (fun () ->
                                      (renderers.ToArray() |> Array.item (round - 1)).Disposals = 1)

                              let previous = renderers.ToArray()[round - 1]
                              let count = previous.Requests.Length
                              do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden true)))
                              do! terminal.WaitFor("[m display]", lifetime.Token)

                              do!
                                  waitFor "companion color restored" (fun () ->
                                      terminal.Cell(42, 12)
                                      |> Option.exists (fun cell ->
                                          cell.Background = Nullable(TestColor.FromRgb(255uy, 127uy, 80uy))))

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
          testCaseTask "companion shortcuts save display and color through Config, resize, and restart"
          <| fun () ->
              task {
                  use packs = new Packs()

                  ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok

                  let background = 245uy, 241uy, 233uy

                  let presentation =
                      TestPresentation(width = 80, height = 24, background = background, kitty = true, sixel = true)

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
                          let! startup = peer.ReadRequest cancellation.Token

                          match startup with
                          | Request.Settings(id, SettingsRequest.Get _) ->
                              do!
                                  peer.Notify(
                                      Notification.Settings(id, SettingsFixtures.unconfigured),
                                      cancellation.Token
                                  )
                          | other -> failtestf "Expected startup settings request, got %A" other

                          let setupHint = "! No model configured · Enter or /setup"
                          do! presentation.WaitFor(setupHint, cancellation.Token)

                          let isChars cell =
                              cell.Text = " "
                              && cell.Background = Nullable(TestColor.FromRgb(255uy, 127uy, 80uy))

                          do! waitFor "Chars flat art" (fun () -> presentation.Cell(40, 12) |> Option.exists isChars)
                          let! datum = presentation.WaitForBounds("footer.supporting", cancellation.Token)
                          let rows = presentation.Screen.Split('\n')
                          Expect.stringContains rows[datum.Y] setupHint "the datum offers setup over the companion"
                          Expect.isFalse (presentation.ScreenContains "◇ Galatea") "the companion has no landing title"

                          Expect.isFalse
                              (presentation.ScreenContains "No model configured. …standing by.")
                              "the setup callout leaves the character visible"

                          do! presentation.TabToMetric("footer.details", cancellation.Token)
                          let! landing = presentation.WaitForBounds("conversation", cancellation.Token)
                          let x, y = landing.X + 1, landing.Y + 1
                          presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
                          do! presentation.WaitForFocusedMetric(ComposerControl.Editor.key, cancellation.Token)
                          presentation.Push "\r"
                          do! presentation.WaitFor("◇ Quick setup", cancellation.Token)
                          presentation.Push "\u001b"
                          do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                          presentation.Push "\u001bv"
                          do! presentation.WaitFor("[c color]", cancellation.Token)
                          Expect.isTrue (presentation.ScreenContains "c color") "2D shows the color shortcut"

                          let stageAt columns =
                              presentation.Bounds stage
                              |> Option.exists (fun bounds -> bounds.Width = columns)

                          for columns, expected, absent in
                              [ 20, "Esc show UI", "m display"; 30, "m display", "c color" ] do
                              presentation.Resize(columns, 24)
                              do! presentation.WaitFor(expected, cancellation.Token)

                              do!
                                  waitFor $"compact stage hints at %d{columns} columns" (fun () ->
                                      stageAt columns
                                      && presentation.ScreenContains expected
                                      && not (presentation.ScreenContains absent))

                          presentation.Resize(80, 24)

                          do!
                              waitFor "full stage hints" (fun () ->
                                  stageAt 80 && presentation.ScreenContains "[c color]")

                          Expect.isFalse (presentation.ScreenContains "Arrows orbit") "2D has no orbit hint"
                          Expect.isFalse (presentation.ScreenContains "± zoom") "2D has no zoom hint"
                          let center () = presentation.Cell(40, 12)

                          let isDot cell =
                              let code = Char.ConvertToUtf32(cell.Text, 0)
                              code >= 0x2801 && code <= 0x28ff

                          let saved () =
                              (ClientPreferences.load packs.Preferences |> ok).companion

                          presentation.Push "m"

                          do!
                              waitFor "Pixel half blocks" (fun () ->
                                  center () |> Option.exists (fun cell -> cell.Text = "▀"))

                          Expect.equal (saved ()).Display CellDisplay.Pixel "Pixel saved before rendering"
                          presentation.Push "m"
                          do! waitFor "Braille sprite-colored dots" (fun () -> center () |> Option.exists isDot)
                          let braille = center () |> Option.get
                          Expect.equal (saved ()).Display CellDisplay.Braille "Braille saved before rendering"

                          let expectedBackdrop =
                              match (TerminalTheme.createForBackground (Some background)).RecessedWell with
                              | Rgb(r, g, b) -> Nullable(TestColor.FromRgb(r, g, b))
                              | color -> failtestf "Expected a light RGB backdrop, got %A" color

                          Expect.equal
                              braille.Background
                              expectedBackdrop
                              "light terminal palette reaches the live companion"

                          let backup = Path.Combine(packs.Root, "saved-tui.json")
                          File.Move(packs.Preferences, backup)
                          Directory.CreateDirectory(packs.Preferences) |> ignore

                          try
                              presentation.Push "\u001b[99;2u"
                              do! presentation.WaitFor("Preferences path is a directory.", cancellation.Token)
                              do! presentation.WaitForFocusedMetric(stage, cancellation.Token)

                              Expect.equal
                                  (center () |> Option.get).Foreground
                                  braille.Foreground
                                  "failed save leaves the rendered color"
                          finally
                              Directory.Delete packs.Preferences
                              File.Move(backup, packs.Preferences)

                          presentation.Push "\u001b[99;2u"

                          do!
                              waitFor "Mono theme-colored dots" (fun () ->
                                  center ()
                                  |> Option.exists (fun cell ->
                                      cell.Text = braille.Text && cell.Foreground <> braille.Foreground))

                          Expect.equal (saved ()).Display CellDisplay.Braille "color keeps geometry"
                          Expect.equal (saved ()).Color StageColor.Mono "Mono persisted before rendering"

                          let assertCellOutput () =
                              Expect.isFalse (presentation.Output.Contains "\u001b_Ga=T") "no Kitty frame"
                              Expect.isFalse (presentation.Output.Contains "\u001bP0;1;0q") "no Sixel frame"

                          assertCellOutput ()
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
                          do! presentation.WaitFor("Companion color", cancellation.Token)
                          do! presentation.WaitFor("Companion emotes", cancellation.Token)
                          Expect.isTrue (presentation.ScreenContains "‹ braille ›") "Config reflects shortcut display"
                          Expect.isTrue (presentation.ScreenContains "‹ mono ›") "Config reflects shortcut color"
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
                                      && not (
                                          row.Contains("display") || row.Contains("emotes") || row.Contains("color")
                                      )))

                          presentation.Push "\u001b[C"

                          do!
                              waitFor "character saved" (fun () ->
                                  (ClientPreferences.load packs.Preferences |> ok).companion.Mode = CompanionMode.Character
                                      "claude")

                          presentation.Push "\u001b[B"

                          for display in
                              [ CellDisplay.Chars; CellDisplay.Pixel; CellDisplay.Braille; CellDisplay.Chars ] do
                              presentation.Push "\u001b[C"

                              do!
                                  waitFor $"%s{display.Key} display saved" (fun () ->
                                      (saved ()).Display = display
                                      && presentation.ScreenContains $"‹ %s{display.Key} ›")

                          presentation.Push "\u001b[B"

                          do!
                              waitFor "color row selected" (fun () ->
                                  presentation.FocusedListItem
                                  |> Option.exists (fun row -> row.Contains "Companion color"))

                          presentation.Push "\u001b[C"

                          do!
                              waitFor "Color saved" (fun () ->
                                  (saved ()).Color = StageColor.Color && presentation.ScreenContains "‹ color ›")

                          presentation.Push "\u001b[C"

                          do!
                              waitFor "Mono saved again" (fun () ->
                                  (saved ()).Color = StageColor.Mono && presentation.ScreenContains "‹ mono ›")

                          presentation.Push "\u001b[B\u001b[C"

                          do!
                              waitFor "emotes saved" (fun () ->
                                  not (ClientPreferences.load packs.Preferences |> ok).companion.Emotes)

                          presentation.Push "\u001b"

                          do!
                              waitFor "Config filter cleared" (fun () ->
                                  not (presentation.ScreenContains "[Esc Clear filter]"))

                          presentation.Push "\u001b"
                          do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                          presentation.Resize(19, 24)
                          do! presentation.WaitForNoBounds(stage, cancellation.Token)
                          Expect.isFalse (presentation.ScreenContains "Esc show UI") "native UI survives narrow resize"
                          presentation.Resize(80, 24)
                          let! _ = presentation.WaitForBounds(stage, cancellation.Token)
                          assertCellOutput ()

                          do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                          presentation.Push "\u001bv"
                          do! presentation.WaitForFocusedMetric(stage, cancellation.Token)
                          let beforePaste = saved ()
                          presentation.Push "\u001b[200~mcMC\u001b[201~ \r\u0010\u001bp"
                          presentation.Resize(19, 24)
                          do! presentation.WaitFor("[Esc show UI]", cancellation.Token)
                          do! waitFor "narrow hidden stage" (fun () -> stageAt 19)

                          Expect.isFalse
                              (presentation.ScreenContains "Message Galatea")
                              "narrow resize keeps the stage hidden"

                          presentation.Resize(80, 24)
                          do! waitFor "stage restored to 80 columns" (fun () -> stageAt 80)
                          Expect.equal (saved ()).Color beforePaste.Color "paste leaves color alone"
                          Expect.equal (saved ()).Display beforePaste.Display "paste leaves display alone"
                          presentation.Push "m"

                          do!
                              waitFor "Pixel saved from the hidden stage" (fun () ->
                                  (saved ()).Display = CellDisplay.Pixel)
                      }

                  let cleanup () =
                      task {
                          cancellation.Cancel()
                          do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                      }

                  do! Galatea.TestSupport.withAsyncCleanup exercise cleanup

                  let restarted = TestPresentation(width = 80, height = 24, background = background)
                  use restartedPeer = new ClientConnectionFixture()
                  use restartedLifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                  let restartedRun =
                      TerminalClient.runWithPreferences
                          restarted.Device
                          restarted.Attach
                          (fun _ -> Ok())
                          (Some packs.Preferences)
                          packs.Root
                          "main"
                          restartedPeer.Connection
                          restartedLifetime.Token

                  do!
                      Galatea.TestSupport.withAsyncCleanup
                          (fun () ->
                              task {
                                  let! _ = restarted.WaitForBounds(stage, restartedLifetime.Token)

                                  do!
                                      waitFor "Pixel restored on restart" (fun () ->
                                          restarted.Cell(40, 12) |> Option.exists (fun cell -> cell.Text = "▀"))

                                  restarted.Push "/config\r"

                                  do!
                                      restarted.WaitForFocusedMetric(
                                          PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields,
                                          restartedLifetime.Token
                                      )

                                  restarted.Push "/Companion"
                                  do! restarted.WaitFor("‹ pixel ›", restartedLifetime.Token)
                                  do! restarted.WaitFor("‹ mono ›", restartedLifetime.Token)
                              })
                          (fun () ->
                              task {
                                  restartedLifetime.Cancel()
                                  do! restartedRun.WaitAsync(TimeSpan.FromSeconds 5.)
                              })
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
                hiddenInputTests
                hintTests
                settingsTests ]
          journeys ]
