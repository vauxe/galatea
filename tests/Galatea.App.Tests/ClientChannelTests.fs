module Galatea.App.ClientChannelTests

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests
open Galatea.TestSupport

let private act action state =
    ClientTransition.update 0L (ClientEvent.Act action) state

let private apply action = act action >> fst

let private receive message =
    ClientTransition.update 0L (ClientEvent.Received message)

let private note message = receive message >> fst
let private channel action = act (ClientAction.Channel action)
let private manage action = channel action >> fst

let private baseState () =
    ClientState.create (Path.GetTempPath()) "private"

let private human handle : ChannelMember =
    { actor_kind = ChannelActorKind.Human
      actor_id = handle
      handle = handle
      muted = false
      last_seen_seq = 0L
      joined_at = 0L
      state = None
      question = None }

let private agent handle state =
    { human handle with
        actor_kind = ChannelActorKind.Session
        actor_id = "session-" + handle
        state = Some state }

let private session sid : SessionSnapshot =
    { instance = "host"
      session = sid
      selector = sid
      title = Some sid
      preview = ""
      parent = None
      root = sid
      profile = None
      workspace_write = None
      head = None
      state = SessionRunState.Idle
      stepping = false
      todos = None
      question = None
      binding =
        { provider = Some "openai"
          model = "echo"
          reasoning_effort = None
          workdir = Path.GetTempPath()
          tools = []
          permission_mode = SessionPermissionMode.Ask }
      budget_limit = None
      tokens_charged = 0L
      context =
        { estimated_tokens = None
          window_tokens = 4096L } }

let private room members : ChannelSnapshot =
    { channel_id = "room"
      title = "Review"
      kind = ChannelKind.Group
      ttl_budget = 6
      coordinator = None
      archived = false
      created_at = 0L
      updated_at = 0L
      latest_seq = 0L
      members = members }

let private post (channel: ChannelSnapshot) seq sid handle content : ChannelMessage =
    { channel_id = channel.channel_id
      id = "post-" + string<int64> seq
      seq = seq
      sender_kind =
        if sid = None then
            ChannelActorKind.Human
        else
            ChannelActorKind.Session
      sender_id = defaultArg sid handle
      session_id = sid
      handle = handle
      content = content
      mentions = []
      created_at = seq }

let private live (message: ChannelMessage) =
    Notification.ChannelMessage(message.channel_id, message.session_id, message.handle, message)

let private sends =
    List.choose (function
        | ClientEffect.Send request -> Some request
        | _ -> None)

let private channelRequest expected effects =
    match sends effects with
    | [ Request.Channel(id, request) ] ->
        Expect.equal request expected "emits the scoped channel request"
        id
    | actual -> failtestf "Expected %A, got %A" expected actual

let private listed snapshots cursor state =
    let drawer, effects = act (ClientAction.OpenPanel PanelKind.Channels) state
    let id = channelRequest (ChannelRequest.List(None, 16)) effects
    note (Notification.Channel(id, ChannelReply.Listed(snapshots, cursor))) drawer

let private enter snapshot state =
    listed [ snapshot ] None state
    |> channel (ChannelAction.Open snapshot.channel_id)

let private subscribe (snapshot: ChannelSnapshot) =
    receive (Notification.Channel("runtime-request", ChannelReply.Subscribed(Some snapshot)))

let private composer text (state: ClientSnapshot) =
    state
    |> apply (ClientAction.SetEditor(ClientState.composerKey state, TextEditor text))

let private field key value =
    apply (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.SetFieldText(PanelField.Detail key, value)))

let private problem id text =
    Notification.Problem
        { id = Some id
          session = None
          code = ProblemCode.Refused
          text = text }

let private refusal id text = note (problem id text)

let private history cid posts cursor id =
    Notification.Channel(
        id,
        ChannelReply.History
            { channel_id = cid
              messages = posts
              next_after = cursor }
    )

let private question id text options =
    { id = id
      kind = QuestionKind.Prompt
      text = text
      options = options }

let private approval id =
    { question
          id
          "Authorize shell?\nWorking directory: /project\n{\"command\":\"echo review\"}"
          [ "Deny"; "Approve once" ] with
        kind = QuestionKind.Approval }

let private waiting handle prompt =
    { agent handle SessionRunState.Waiting with
        question = Some prompt }

let private manageRoom snapshot state =
    let loading, effects =
        listed [ snapshot ] None state
        |> channel (ChannelAction.Manage snapshot.channel_id)

    let id = channelRequest (ChannelRequest.Get snapshot.channel_id) effects
    note (Notification.Channel(id, ChannelReply.Found snapshot)) loading

let private browserIds (state: ClientSnapshot) =
    match state.panel |> Option.map _.state with
    | Some(PanelState.Channels browser) -> browser.ids
    | other -> failtestf "Expected channel list, got %A" other

let private withPrivateRecovery (state: ClientSnapshot) =
    { state with
        pending =
            state.pending.Add(
                "unconfirmed",
                { target = "private"
                  panelScope = None
                  context = RequestContext.Message MessageOrigin.Composer
                  request =
                    Request.Message
                        { id = "unconfirmed"
                          target = MessageTarget.Session "private"
                          text = "Private unconfirmed text"
                          attachments = []
                          require_idle = None
                          idle_overrides = None
                          context_only = false }
                  current = true }
            )
        drafts =
            state.drafts.Add(
                "recovered",
                PromptDraft.Recovered
                    { surface = ActiveSurface.Session "private"
                      editor = TextEditor "Private recovered text"
                      attachments = []
                      admission = AdmissionState.Refused }
            ) }

let private unitTests =
    testList
        "unit"
        [ testCase "a focused channel suppresses attention for its Session members"
          <| fun () ->
              let member_ = agent "worker" SessionRunState.Running
              let human_ = human "reader"
              let snapshot = room [ human_; member_ ]

              let emit sid =
                  let idle = session sid

                  let running =
                      { idle with
                          state = SessionRunState.Running
                          stepping = true }

                  let waiting =
                      { idle with
                          state = SessionRunState.Waiting
                          question = Some(approval "permission") }

                  let viewing =
                      baseState ()
                      |> note (Notification.Session running)
                      |> enter snapshot
                      |> fst
                      |> subscribe snapshot
                      |> fst

                  Expect.equal viewing.active (ActiveSurface.Channel snapshot.channel_id) "the channel is on screen"

                  let blurred, _ =
                      ClientTransition.update
                          0L
                          (ClientEvent.TerminalFocusChanged false)
                          (ClientTransition.update 5000L ClientEvent.Tick viewing |> fst)

                  let attention next state =
                      receive (Notification.Session next) state
                      |> snd
                      |> List.exists (function
                          | ClientEffect.NotifyAttention _ -> true
                          | _ -> false)

                  [ attention idle viewing; attention waiting viewing; attention idle blurred ]

              Expect.equal (emit member_.actor_id) [ false; false; true ] "focus controls member notifications"
              Expect.equal (emit human_.actor_id) [ false; false; true ] "focus gating applies across surfaces"

          testCase "channel browser opens on its list and replies keep the current control"
          <| fun () ->
              let snapshot = room [ human "me" ]
              let drawer, effects = act (ClientAction.OpenPanel PanelKind.Channels) (baseState ())
              let id = channelRequest (ChannelRequest.List(None, 16)) effects
              let back = PanelControlKey.scroll PanelKind.Channels PanelScroll.Content

              let list = PanelControlKey.list PanelKind.Channels PanelListSlot.Main

              let focus key (state: ClientSnapshot) =
                  { state with
                      interaction =
                          { state.interaction with
                              terminal =
                                  { state.interaction.terminal with
                                      FocusedKey = key
                                      FocusedRegion = FocusRegion.Panel.key } } }

              Expect.equal drawer.focusOrigin.key (Some list) "initial empty list receives focus"

              for initial in [ drawer; focus back drawer ] do
                  let browser =
                      note (Notification.Channel(id, ChannelReply.Listed([ snapshot ], Some "room"))) initial

                  Expect.equal browser.focusOrigin initial.focusOrigin "first page preserves focus"

                  let loading, effects =
                      browser |> focus back |> channel (ChannelAction.ListMore "room")

                  let more = channelRequest (ChannelRequest.List(Some "room", 16)) effects
                  let second = { snapshot with channel_id = "second" }

                  let paged =
                      note (Notification.Channel(more, ChannelReply.Listed([ second ], None))) loading

                  Expect.equal (browserIds paged) [ "room"; "second" ] "pagination appends the next page"
                  Expect.equal paged.focusOrigin.key (Some back) "pagination does not steal focus"

          testCase "idle channel Ctrl+C clears a draft and exits on an empty composer"
          <| fun () ->
              let room, _ = enter (room [ human "me" ]) (baseState () |> composer "private draft")

              let cleared, effects =
                  room |> composer "channel draft" |> act ClientAction.HandleInterrupt

              Expect.isEmpty effects "clearing the draft does not exit or cancel"
              Expect.equal (ClientState.composerEditor cleared).Text "" "Ctrl+C clears the channel composer"

              Expect.equal
                  (cleared.interaction.editor (EditorKey.Message "private")).Text
                  "private draft"
                  "the other composer keeps its draft"

              let _, effects = act ClientAction.HandleInterrupt cleared
              Expect.contains effects ClientEffect.Quit "Ctrl+C on the idle empty channel requests exit"

          testCase "deletion confirmation returns to the channel list after local or remote deletion"
          <| fun () ->
              let snapshot = room [ human "me" ]
              let managed = manageRoom snapshot (baseState ())
              let confirming = manage (ChannelAction.ConfirmDelete snapshot.channel_id) managed
              let deleting, effects = channel ChannelAction.Save confirming
              let id = channelRequest (ChannelRequest.Delete snapshot.channel_id) effects
              let removed = note (Notification.ChannelDeleted snapshot.channel_id) deleting

              let completed =
                  note (Notification.Channel(id, ChannelReply.Deleted snapshot.channel_id)) removed

              let remote, effects =
                  confirming
                  |> note (Notification.ChannelDeleted snapshot.channel_id)
                  |> channel ChannelAction.Save

              Expect.isEmpty effects "already deleted channels do not send another deletion"

              let replyOnly =
                  note (Notification.Channel(id, ChannelReply.Deleted snapshot.channel_id)) deleting

              for result in [ completed; remote; replyOnly ] do
                  Expect.isEmpty (browserIds result) "the channel list is open and the deleted row is gone"
                  Expect.isEmpty result.coveredPanels "the dead Manage page is removed"

          testCase "channel copies use the channel for clipboard status and errors"
          <| fun () ->
              let snapshot = room [ human "me"; agent "reviewer" SessionRunState.Idle ]
              let opened, _ = enter snapshot (baseState ())
              let channelView = opened.activeChannel.Value
              let message = post snapshot 1L (Some "session-reviewer") "reviewer" "copied reply"
              let reader = opened.interaction.reader opened.readerKey

              let reader =
                  ClientChannels.entries
                      { channelView with
                          messages = Map.ofList [ message.seq, message ] }
                  |> reader.SetEntries

              let opened =
                  { opened with
                      interaction =
                          { opened.interaction with
                              readers = Map.ofList [ opened.readerKey, reader ] } }

              let _, latest = act ClientAction.CopyLatest opened
              Expect.contains latest (ClientEffect.Copy("room", "copied reply")) "latest reply targets the room"

              let selected = (TextEditor "composer selection").SelectAll()

              let opened =
                  apply (ClientAction.SetEditor(ClientState.composerKey opened, selected)) opened

              let _, copy = act ClientAction.CopyComposerSelection opened
              Expect.contains copy (ClientEffect.Copy("room", "composer selection")) "editor copy targets the room"

              let advance event = ClientTransition.update 0L event >> fst
              let copying = advance (ClientEvent.ClipboardStarted("copy", "room", None)) opened
              Expect.equal copying.notice (Some "Copying...") "channel shows clipboard progress"

              let copied =
                  advance (ClientEvent.ClipboardFinished("copy", "room", Ok ClipboardDelivery.Native)) copying

              Expect.equal copied.notice (Some "Copied.") "channel shows clipboard success"

              let failed =
                  advance (ClientEvent.ClipboardFinished("copy", "room", Error "Clipboard failed.")) copying

              Expect.equal failed.notice (Some "Clipboard failed.") "channel shows clipboard failure"

              Expect.isTrue
                  (failed.feedback.conditions.ContainsKey(FeedbackOwner.Local("room", ClientOperation.Copy)))
                  "failure belongs to the originating channel"

              Expect.isFalse
                  (failed.feedback.conditions.ContainsKey(FeedbackOwner.Local("private", ClientOperation.Copy)))
                  "private Session has no clipboard failure"

          testCase "a refused channel post preserves newer typing and recovers the original"
          <| fun () ->
              let opened, _ = enter (room [ human "me" ]) (baseState ())

              let submitted, effects =
                  opened |> composer "original" |> act ClientAction.ComposerEnter

              let id = channelRequest (ChannelRequest.Post("room", None, "original")) effects
              let refused = submitted |> composer "newer draft" |> refusal id "Post refused."
              Expect.equal (ClientState.composerEditor refused).Text "newer draft" "new typing survives"
              let recoveryId, recovered = List.exactlyOne refused.recoveredDrafts

              Expect.equal
                  (recoveryId, recovered.surface, recovered.editor.Text, recovered.admission)
                  (id, ActiveSurface.Channel "room", "original", AdmissionState.Refused)
                  "recovery is scoped to the room"

              for action in [ ClientAction.ComposerDelete; ClientAction.HandleInterrupt ] do
                  let alerts, effects = refused |> composer "" |> act action
                  Expect.isFalse (List.contains ClientEffect.Quit effects) "empty composer protects the recovery"
                  Expect.equal (alerts.panel |> Option.map _.name) (Some PanelKind.Notice) "exit opens Alerts"
                  let _, effects = act (ClientAction.CopyRecovered id) alerts
                  Expect.contains effects (ClientEffect.Copy("room", "original")) "recovered post can be copied"
                  let restored = apply (ClientAction.RestoreRecovered id) alerts
                  Expect.equal (ClientState.composerEditor restored).Text "original" "restore the original editor"
                  Expect.isEmpty restored.recoveredDrafts "restored draft no longer needs recovery"

          testCase "an unconfirmed channel post keeps its original request for retry after reconnect"
          <| fun () ->
              let snapshot = room [ human "me"; human "other" ]
              let opened, _ = enter snapshot (baseState ())

              let submitted, effects =
                  opened |> composer "original @worker" |> act ClientAction.ComposerEnter

              let operation = ChannelRequest.Post("room", Some "me", "original @worker")
              let id = channelRequest operation effects
              let original = Request.Channel(id, operation)

              let disconnected, _ =
                  submitted
                  |> composer "newer draft"
                  |> ClientTransition.update 0L (ClientEvent.Disconnected "went offline")

              Expect.equal disconnected.pending[id].request original "request stayed frozen"
              Expect.isEmpty disconnected.recoveredDrafts "unknown delivery does not restore a draft"
              Expect.equal (ClientState.composerEditor disconnected).Text "newer draft" "new typing survives"
              let alerts, _ = disconnected |> composer "" |> act ClientAction.ComposerDelete
              Expect.equal (alerts.panel |> Option.map _.name) (Some PanelKind.Notice) "exit opens Alerts"

              let reconnected, _ = ClientTransition.update 0L ClientEvent.Reconnected disconnected

              let suggestions =
                  CommandSuggestions.omni
                      { OmniPaletteState.create () with
                          editor = TextEditor "retry" }
                      reconnected
                  |> CommandCompletion.matches
                  |> List.map _.action

              Expect.contains suggestions (ClientAction.RetryPending id) "Omni offers a retry in the room"
              let _, effects = act (ClientAction.RetryPending id) reconnected
              Expect.equal effects [ ClientEffect.Send original ] "retry sends the same ID, handle and text"

              let accepted =
                  reconnected
                  |> note (Notification.Channel(id, ChannelReply.Posted(post snapshot 1L None "me" "original @worker")))

              Expect.isFalse (accepted.pending.ContainsKey id) "receipt settles the pending post"
              Expect.isFalse (accepted.drafts.ContainsKey id) "receipt retires its submitted draft"

              let refused = refusal id "Post refused." reconnected

              Expect.equal
                  (List.exactlyOne refused.recoveredDrafts |> snd).editor.Text
                  "original @worker"
                  "confirmed refusal recovers the draft"

          testCase "channel prompts do not inherit a private approval with the same ID"
          <| fun () ->
              let id = "task/shared"
              let privateApproval = approval id

              let privateSession =
                  { session "private" with
                      state = SessionRunState.Waiting
                      question = Some privateApproval }

              let initial =
                  baseState ()
                  |> note (Notification.Session privateSession)
                  |> note (
                      Notification.Task
                          { session = privateSession.session
                            id = "shared"
                            call_id = "same-id"
                            name = "private tool"
                            arguments = "{}"
                            state = TaskRunState.Waiting
                            started_at_ms = None
                            summary =
                              { action = "private tool"
                                subject = None
                                outcome = None } }
                  )

              Expect.isSome (ClientState.userApprovalCall id initial) "fixture has a colliding call"

              Expect.isTrue
                  (PanelControls.questionIsApproval (Some privateApproval) initial)
                  "private question is an approval"

              let prompt = question id "Authorize this suggestion?" [ "Deny"; "Approve once" ]
              let opened, _ = enter (room [ waiting "reviewer" prompt ]) initial

              Expect.isFalse
                  (PanelControls.questionIsApproval (Some privateApproval) opened)
                  "the dock uses the active channel prompt even when the private approval shares its ID"

          testCase "dismissed Question dock opens on a new member's question and keeps the answer footer"
          <| fun () ->
              let alpha = waiting "alpha" (approval "shared")
              let beta = agent "beta" SessionRunState.Running
              let snapshot = room [ alpha; beta ]
              let opened, _ = enter snapshot (baseState ())
              let closed = apply ClientAction.Escape opened
              Expect.isNone closed.panel "Escape dismisses the dock"

              Expect.equal
                  (ClientBottomPane.supporting 100 closed).action
                  (Some FooterAction.Question)
                  "a group without humans still offers Answer question"

              let unchanged = note (Notification.ChannelUpdated snapshot) closed
              Expect.isNone unchanged.panel "existing questions stay dismissed"

              let beta = waiting "beta" (question "shared" "New question from beta" [])

              let incoming =
                  note
                      (Notification.ChannelUpdated
                          { snapshot with
                              members = [ alpha; beta ] })
                      unchanged

              Expect.equal incoming.channelQuestion (Some beta.actor_id) "new member becomes the selected question"
              Expect.equal incoming.panel.Value.state (PanelState.Question beta.question) "new question opens the dock"

          testCaseTask "a held Cancel turn cannot cancel a different waiting member"
          <| fun () ->
              task {
                  let alpha = waiting "alpha" (question "alpha" "Alpha question" [])
                  let bravo = waiting "bravo" (question "bravo" "Bravo question" [])
                  let mutable state = enter (room [ alpha; bravo ]) (baseState ()) |> fst
                  let actions = System.Collections.Concurrent.ConcurrentQueue<ClientAction>()
                  let scope = state.panel.Value.scope

                  let handled =
                      TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                  let terminal = TestPresentation(100, 30)
                  use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                  let token = deadline.Token

                  let inputs: TerminalClientView.FrameInputs =
                      { columns = 100
                        lines = 30
                        palette = TerminalTheme.createForBackground None
                        pulse = 0
                        dispatch = actions.Enqueue



                        terminalLink = None
                        nextCompanionDisplay = fun display -> display.Next
                        nextCompanionCharacter = None
                        renderAvatar = None }

                  let render () =
                      TerminalClientView.render inputs state
                      |> Ui.bind (fun bindings -> bindings.Bind("F12", fun () -> handled.SetResult()))

                  let app, running = startView terminal render token

                  let key sid =
                      PanelControlKey.button PanelKind.Question (PanelButton.CancelMemberTurn sid)

                  do!
                      withAsyncCleanup
                          (fun () ->
                              task {
                                  let! before = terminal.WaitForBounds(key alpha.actor_id, token)
                                  let press = sprintf "\u001b[<0;%d;%dM" (before.X + 1) (before.Y + 1)
                                  let release = sprintf "\u001b[<0;%d;%dm" (before.X + 1) (before.Y + 1)
                                  terminal.Push press
                                  do! terminal.WaitForFocusedMetric(key alpha.actor_id, token)

                                  app.Post(fun () -> state <- apply (ClientAction.ChannelQuestion 1) state)
                                  do! terminal.WaitFor("@bravo", token)
                                  let! after = terminal.WaitForBounds(key bravo.actor_id, token)
                                  Expect.equal after before "the new Cancel turn occupies the held coordinates"

                                  terminal.Push(release + press + release + "\u001b[24~")
                                  do! handled.Task.WaitAsync token

                                  Expect.sequenceEqual
                                      actions
                                      [ ClientAction.PanelGesture(
                                            scope,
                                            [ ClientAction.CancelChannelMember bravo.actor_id ]
                                        ) ]
                                      "only the fresh click dispatches"
                              })
                          (fun () -> stopView app running)
              }

          testCaseTask "a held Submit cannot send a different waiting member's draft"
          <| fun () ->
              task {
                  let alpha = waiting "alpha" (question "shared" "Alpha question" [])
                  let bravo = waiting "bravo" (question "shared" "Bravo question" [])

                  let mutable state =
                      enter (room [ alpha; bravo ]) { baseState () with connected = true }
                      |> fst
                      |> apply (ClientAction.AppendQuestionAnswer("shared", "Alpha draft"))
                      |> apply (ClientAction.ChannelQuestion 1)
                      |> apply (ClientAction.AppendQuestionAnswer("shared", "Bravo draft"))
                      |> apply (ClientAction.ChannelQuestion -1)

                  let requests = System.Collections.Concurrent.ConcurrentQueue<Request>()

                  let handled =
                      TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                  let terminal = TestPresentation(100, 30)
                  use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                  let token = deadline.Token

                  let dispatch action =
                      let next, effects = act action state
                      state <- next
                      sends effects |> List.iter requests.Enqueue

                  let inputs: TerminalClientView.FrameInputs =
                      { columns = 100
                        lines = 30
                        palette = TerminalTheme.createForBackground None
                        pulse = 0
                        dispatch = dispatch



                        terminalLink = None
                        nextCompanionDisplay = fun display -> display.Next
                        nextCompanionCharacter = None
                        renderAvatar = None }

                  let render () =
                      TerminalClientView.render inputs state
                      |> Ui.bind (fun bindings -> bindings.Bind("F12", fun () -> handled.SetResult()))

                  let app, running = startView terminal render token

                  let key sid =
                      PanelControlKey.button PanelKind.Question (PanelButton.SubmitAnswer(sid, "shared"))

                  do!
                      withAsyncCleanup
                          (fun () ->
                              task {
                                  let! before = terminal.WaitForBounds(key alpha.actor_id, token)
                                  let press = sprintf "\u001b[<0;%d;%dM" (before.X + 1) (before.Y + 1)
                                  let release = sprintf "\u001b[<0;%d;%dm" (before.X + 1) (before.Y + 1)
                                  terminal.Push press
                                  do! terminal.WaitForFocusedMetric(key alpha.actor_id, token)

                                  app.Post(fun () -> dispatch (ClientAction.ChannelQuestion 1))
                                  do! terminal.WaitFor("Bravo draft", token)
                                  let! after = terminal.WaitForBounds(key bravo.actor_id, token)
                                  Expect.equal after before "the new Submit occupies the held coordinates"

                                  terminal.Push(release + "\u001b[24~")
                                  do! handled.Task.WaitAsync token
                                  Expect.isEmpty requests "the stale release sends no answer"

                                  terminal.Push(press + release)
                                  do! terminal.WaitFor("Alpha draft", token)

                                  match requests.ToArray() with
                                  | [| Request.Answer(_, sid, "shared", "Bravo draft") |] ->
                                      Expect.equal sid bravo.actor_id "a fresh click submits Bravo's saved draft"
                                  | actual -> failtestf "Expected one answer, got %A" actual
                              })
                          (fun () -> stopView app running)
              }

          testCase "deleted or refused channels keep their drafts and notices after deleting the fallback Session"
          <| fun () ->
              let snapshot = room [ human "me" ]
              let initial = baseState () |> note (Notification.Session(session "private"))
              let opened, _ = enter snapshot initial
              let drafted = composer "retained channel draft" opened

              let refused, _ =
                  ClientTransition.update
                      0L
                      (ClientEvent.ChannelSubscriptionFailed(
                          "room",
                          { id = Some "subscribe"
                            session = None
                            code = ProblemCode.Refused
                            text = "Channel subscription refused." }
                      ))
                      drafted

              let deleted = note (Notification.ChannelDeleted "room") drafted

              for fallback, expected in
                  [ deleted, "The channel was deleted. Draft preserved in Alerts."
                    refused, "Channel subscription refused." ] do
                  Expect.equal fallback.active initial.active "eviction returns to the fallback Session"
                  Expect.stringContains fallback.notice.Value expected "eviction feedback appears on the fallback"
                  let after = note (Notification.Deleted("delete-private", "private", 1)) fallback
                  Expect.isFalse (after.sessions.ContainsKey "private") "the unrelated Session was removed"
                  Expect.stringContains after.notice.Value expected "eviction feedback survives removal"

                  let details = ClientState.noticeDetails after

                  Expect.equal
                      (after.recoveredDrafts |> List.map (fun (_, draft) -> draft.editor.Text))
                      [ "retained channel draft" ]
                      "Alerts still contain the preserved text"

                  Expect.stringContains details expected "Alerts still explain the eviction"

          testCase "deleted channel alerts stay independent until each channel's last draft is restored"
          <| fun () ->
              let first = room [ human "me" ]
              let second = { first with channel_id = "other-room" }
              let opened, _ = enter first (baseState ())

              let submitted, effects =
                  opened |> composer "refused post" |> act ClientAction.ComposerEnter

              let refusedId =
                  channelRequest (ChannelRequest.Post("room", None, "refused post")) effects

              let deleted =
                  submitted
                  |> composer "unsent post"
                  |> refusal refusedId "Post refused."
                  |> note (Notification.ChannelDeleted first.channel_id)

              let opened, _ = enter second deleted

              let deleted =
                  opened
                  |> composer "another post"
                  |> note (Notification.ChannelDeleted second.channel_id)

              let owner cid =
                  FeedbackOwner.Local(cid, ClientOperation.Recovery)

              let firstId =
                  deleted.recoveredDrafts
                  |> List.find (fun (_, draft) -> draft.editor.Text = "unsent post")
                  |> fst

              let copied =
                  deleted
                  |> apply (ClientAction.Copy "private text")
                  |> apply (ClientAction.CopyRecovered firstId)

              for cid in [ first.channel_id; second.channel_id ] do
                  Expect.isNone copied.feedback.conditions[owner cid].target "each Alert is visible globally"

              let restored = copied |> apply (ClientAction.RestoreRecovered firstId)
              Expect.equal (ClientState.composerEditor restored).Text "unsent post" "restores into the fallback Session"

              Expect.isTrue
                  (restored.feedback.conditions.ContainsKey(owner first.channel_id))
                  "a draft still needs recovery"

              let restored =
                  restored |> composer "" |> apply (ClientAction.RestoreRecovered refusedId)

              Expect.equal (ClientState.composerEditor restored).Text "refused post" "the last draft was restored"

              Expect.isFalse
                  (restored.feedback.conditions.ContainsKey(owner first.channel_id))
                  "the source Alert clears"

              Expect.isTrue
                  (restored.feedback.conditions.ContainsKey(owner second.channel_id))
                  "the other Alert remains"

          testCase "deleting a Session releases staged attachments from pending, queued, and retained drafts"
          <| fun () ->
              let image name =
                  { id = name
                    path = name + ".png"
                    label = name }

              let withImages images =
                  ClientConversations.change "private" (fun view -> { view with attachments = images })

              let first, _ =
                  baseState ()
                  |> withImages [ image "pending" ]
                  |> ClientDrafts.beginMessage "private" "first" "first message" MessageOrigin.Composer

              let queued, effects =
                  first
                  |> withImages [ image "queued" ]
                  |> ClientDrafts.beginMessage "private" "queued" "queued message" MessageOrigin.Composer

              Expect.isEmpty effects "the queued message waits for the first admission"
              Expect.isFalse (queued.pending.ContainsKey "queued") "the queued draft has no pending request"
              Expect.hasLength (ClientState.conversation queued).queued 1 "the message is locally queued"

              let bound =
                  queued
                  |> withImages [ image "current" ]
                  |> note (
                      Notification.Session
                          { session "session-id" with
                              selector = "private" }
                  )
                  |> ClientDrafts.retain
                      "rejected"
                      (ActiveSurface.Session "private")
                      (TextEditor "private")
                      [ image "retained" ]
                      AdmissionState.Refused
                  |> ClientDrafts.retain
                      "channel"
                      (ActiveSurface.Channel "room")
                      (TextEditor "channel")
                      []
                      AdmissionState.Refused

              let removed, effects =
                  receive (Notification.Deleted("delete", "session-id", 1)) bound

              Expect.equal (removed.drafts |> Map.keys |> Seq.toList) [ "channel" ] "only the unrelated draft remains"

              let released =
                  effects
                  |> List.collect (function
                      | ClientEffect.ReleaseAttachments paths -> paths
                      | _ -> [])

              Expect.equal
                  (Set.ofList released)
                  (set [ "pending.png"; "queued.png"; "retained.png"; "current.png" ])
                  "release the evicted clipboard images"

          testCase "channel post, answer and cancellation errors outrank an older Session warning"
          <| fun () ->
              let alpha = waiting "alpha" (question "ask" "Which option?" [ "North" ])
              let beta = waiting "beta" (approval "review")
              let snapshot = room [ human "me"; alpha; beta ]
              let initial = baseState () |> apply (ClientAction.Notice "Older Session warning.")
              let opened, _ = enter snapshot initial
              Expect.equal opened.notice initial.notice "prior warning still exists"

              let check action text start =
                  let sending, effects = act action start
                  let id = sends effects |> List.exactlyOne |> Request.id
                  let refused = refusal id text sending
                  Expect.equal refused.notice (Some text) "the current channel failure is shown"

                  let condition = refused.feedback.conditions[refused.feedback.current.Value]
                  Expect.equal condition.target (Some "room") "feedback belongs to the active channel"

              check
                  ClientAction.ComposerEnter
                  "Channel post failed."
                  (composer "first draft" (apply ClientAction.Escape opened))

              check (ClientAction.AnswerQuestion(alpha.actor_id, "ask", "North")) "Channel answer failed." opened
              check (ClientAction.CancelChannelMember beta.actor_id) "Channel cancellation failed." opened

          testCase "channel commands cannot mutate the private Session and returning restores its composer"
          <| fun () ->
              let initial = baseState () |> composer "private draft"
              let snapshot = room [ human "me" ]
              let openRoom, _ = enter snapshot initial

              Expect.equal openRoom.active (ActiveSurface.Channel "room") "channel is the active surface"
              Expect.equal openRoom.lastSession "private" "fallback Session is retained"
              Expect.equal (ClientState.composerKey openRoom) (EditorKey.ChannelMessage "room") "channel editor key"
              Expect.equal openRoom.readerKey (ReaderKey.Channel "room") "channel reader key"
              Expect.equal (ClientState.composerEditor openRoom).Text "" "private draft stays private"

              for action in
                  [ ClientAction.CompactContext None
                    ClientAction.ForkConversation
                    ClientAction.CyclePermissionMode
                    ClientAction.OpenPanel PanelKind.Rewind
                    ClientAction.OpenPanel PanelKind.Tools
                    ClientAction.InsertComposerText "!" ] do
                  let refused, effects = act action openRoom
                  Expect.isEmpty effects "private action issues no effects"
                  Expect.equal refused.notice (Some "Available in a private Session.") "clear refusal"

              let returned =
                  openRoom
                  |> apply (ClientAction.CompactContext None)
                  |> note (Notification.ChannelDeleted "room")

              Expect.isNone returned.notice "channel conditions stay in Alerts after returning to a private Session"

              Expect.stringContains
                  (ClientState.noticeDetails returned)
                  "Available in a private Session."
                  "the condition remains recoverable"

              let palette = TerminalTheme.createForBackground None
              Expect.equal returned.active initial.active "deleted channel returns to last Session"
              Expect.equal (ClientState.composerEditor returned).Text "private draft" "draft survives"

              Expect.equal
                  (ClientBottomPane.supporting 100 returned)
                  (ClientBottomPane.supporting 100 initial)
                  "private footer unchanged"

              Expect.equal
                  (ClientChrome.horizonSpans palette 100 0 returned)
                  (ClientChrome.horizonSpans palette 100 0 initial)
                  "private Horizon unchanged"

              let ordinary = returned |> composer "" |> apply (ClientAction.TypeComposerText "@")
              Expect.isEmpty (ClientComposer.referenceMembers ordinary) "private completion never includes members"
              let search = ordinary.panel.Value.referenceSearch.Value.id

              let found, _ =
                  ClientTransition.update 0L (ClientEvent.PathsFound(search, [ "script.fs" ])) ordinary

              Expect.equal
                  (ClientComposer.referenceCandidates found)
                  [ "script.fs" ]
                  "private path completion keeps its order"

              let configuring = openRoom |> apply (ClientAction.OpenPanel PanelKind.Settings)
              Expect.equal configuring.active (ActiveSurface.Session "private") "Config targets the fallback"
              let cleared = openRoom |> apply (ClientAction.NewSession "new-private")
              Expect.equal cleared.active (ActiveSurface.Session "new-private") "Clear opens a new private draft"

          testCase "history pages advance through sparse global sequences across a reconnect"
          <| fun () ->
              let snapshot =
                  { room [ human "me" ] with
                      latest_seq = 80L }

              let opened, first = enter snapshot (baseState ())
              let firstId = channelRequest (ChannelRequest.History("room", 0L, 16)) first
              let subscribed, effects = subscribe snapshot opened
              Expect.isEmpty effects "subscribe does not duplicate an outstanding history request"

              let buffered =
                  subscribed |> note (post snapshot 125L None "me" "live during catch-up" |> live)

              Expect.equal buffered.channels["room"].syncedThrough 0L "live does not jump over unread history"

              let next, effects =
                  receive
                      (history
                          "room"
                          [ post snapshot 5L None "me" "first"; post snapshot 24L None "me" "second" ]
                          (Some 24L)
                          firstId)
                      buffered

              let secondId = channelRequest (ChannelRequest.History("room", 24L, 16)) effects

              let next, effects =
                  receive
                      (history
                          "room"
                          [ post snapshot 80L None "me" "third"
                            post snapshot 125L None "me" "live during catch-up" ]
                          None
                          secondId)
                      next

              Expect.isEmpty effects "stops at the observed high-water mark"

              Expect.equal
                  (Map.keys next.channels["room"].messages |> Seq.toList)
                  [ 5L; 24L; 80L; 125L ]
                  "merge and deduplication"

              let liveNext, effects =
                  receive (post snapshot 490L None "me" "valid sparse live event" |> live) next

              Expect.isEmpty effects "sparse live sequence does not fetch history"
              Expect.equal liveNext.channels["room"].syncedThrough 490L "live sequence advances coverage"

              let disconnected, _ =
                  ClientTransition.update 0L (ClientEvent.Disconnected "socket down") liveNext

              Expect.isNone disconnected.subscribedChannel "disconnect resets acknowledged subscription"
              let reconnected, _ = ClientTransition.update 0L ClientEvent.Reconnected disconnected
              let tracking, gap = subscribe { snapshot with latest_seq = 740L } reconnected
              let id = channelRequest (ChannelRequest.History("room", 490L, 16)) gap

              let current =
                  note (history "room" [ post snapshot 740L None "me" "missed while disconnected" ] None id) tracking

              Expect.equal current.channels["room"].syncedThrough 740L "reconnect repairs coverage"
              Expect.equal (current.interaction.reader current.readerKey).Entries.Length 6 "retains old messages"

          testCase "simultaneous member streams are ordered, bounded and settled independently"
          <| fun () ->
              let alpha = agent "alpha" SessionRunState.Running
              let beta = agent "beta" SessionRunState.Running
              let snapshot = room [ human "me"; beta; alpha ]
              let opened, _ = enter snapshot (baseState ())
              let opened, _ = subscribe snapshot opened

              let next =
                  opened
                  |> note (Notification.ChannelDelta("room", beta.actor_id, beta.handle, String.replicate 5000 "😀"))
                  |> note (Notification.ChannelDelta("room", alpha.actor_id, alpha.handle, "a **live** response"))

              let entries = (next.interaction.reader next.readerKey).Entries

              Expect.equal
                  (List.map (fun (e: TranscriptEntry) -> e.summary.text) entries)
                  [ "@alpha"; "@beta" ]
                  "deterministic stream order"

              Expect.equal
                  (List.map (fun (entry: TranscriptEntry) -> entry.state) entries)
                  [ ItemState.Streaming; ItemState.Streaming ]
                  "both streams render live"

              Expect.equal (Encoding.UTF8.GetByteCount entries[1].text) 16384 "caps whole Unicode scalars at 16 KiB"

              let settled =
                  next
                  |> note (post snapshot 18L (Some alpha.actor_id) "alpha" "**final**" |> live)

              Expect.equal
                  (Map.keys settled.channels["room"].streams |> Seq.toList)
                  [ beta.actor_id ]
                  "commit retires only the matching stream"

              let reader = settled.interaction.reader settled.readerKey
              Expect.equal reader.Entries[0].text "**final**" "sender summary stays outside the Markdown"

              let states =
                  [ [ human "me"; alpha ]
                    [ human "me"; { beta with muted = true } ]
                    [ human "me"
                      { beta with
                          state = Some SessionRunState.Idle } ]
                    [ human "me"
                      { beta with
                          state = Some SessionRunState.Closed } ]
                    [ human "me"; waiting beta.handle (approval "beta-q") ] ]

              for members in states do
                  let next =
                      settled
                      |> note (Notification.ChannelUpdated { snapshot with members = members })

                  Expect.isEmpty next.channels["room"].streams "stale stream removed on member settlement"

              let stopped, effects = act ClientAction.Escape opened

              let cancelled =
                  sends effects
                  |> List.choose (function
                      | Request.Control(_, ControlRequest.Cancel sid) -> Some sid
                      | _ -> None)

              Expect.sequenceEqual cancelled [ beta.actor_id; alpha.actor_id ] "Esc cancels running members"
              Expect.isEmpty (snd (act ClientAction.HandleInterrupt stopped)) "duplicate cancels stay single-flight"
              let _, effects = opened |> composer "typing" |> act ClientAction.HandleInterrupt
              Expect.isEmpty effects "interrupt requires an empty channel composer"

          testCase "channel Stop shares keyboard interrupt eligibility and cancellation"
          <| fun () ->
              let member_ = agent "alpha" SessionRunState.Running
              let opened, _ = enter (room [ member_ ]) { baseState () with connected = true }

              let stop state =
                  ClientComposer.controls 80 state
                  |> List.tryPick (fun (label, action) -> if label = "Stop" then Some action else None)

              Expect.equal (stop opened) (Some ClientAction.HandleInterrupt) "Stop uses the keyboard action"

              match snd (act (stop opened).Value opened) |> sends with
              | [ Request.Control(_, ControlRequest.Cancel sid) ] ->
                  Expect.equal sid member_.actor_id "an empty draft permits cancellation"
              | effects -> failtestf "Expected one cancellation, got %A" effects

              for draft in [ "typing"; " " ] do
                  let drafted = composer draft opened
                  Expect.isNone (stop drafted) "any draft text hides Stop"

                  Expect.isEmpty
                      (snd (act ClientAction.HandleInterrupt drafted))
                      "a held Stop or keyboard interrupt still checks the draft"

          testCase "question switcher and scoped replies retain the channel across a private drill"
          <| fun () ->
              let alpha = waiting "alpha" (approval "one")
              let beta = waiting "beta" (question "two" "Which direction?" [ "North" ])
              let snapshot = room [ human "me"; alpha; beta ]
              let opened, _ = enter snapshot (baseState ())
              let opened, _ = subscribe snapshot opened
              let selected = opened |> apply (ClientAction.ChannelQuestion 1)
              Expect.equal selected.channelQuestion (Some beta.actor_id) "switches member"

              let afterAnswer, effects =
                  act (ClientAction.AnswerQuestion(beta.actor_id, "two", "North")) selected

              let id =
                  match sends effects with
                  | [ Request.Answer(id, sid, "two", "North") ] ->
                      Expect.equal sid beta.actor_id "answers the member"
                      id
                  | actual -> failtestf "Unexpected answer effects %A" actual

              Expect.equal
                  afterAnswer.channelQuestion
                  (Some alpha.actor_id)
                  "automatically selects the next unanswered member"

              let settled =
                  afterAnswer |> note (Notification.Accepted(id, beta.actor_id, "two", 1L))

              let _, handles = act (ClientAction.CancelChannelMember alpha.actor_id) settled

              Expect.isTrue
                  (sends handles
                   |> List.exists (function
                       | Request.Control(_, ControlRequest.Cancel sid) -> sid = alpha.actor_id
                       | _ -> false))
                  "inline cancel targets the member"

              let withHistory =
                  (settled, [ 1L .. 18L ])
                  ||> List.fold (fun state i ->
                      note (post snapshot (i * 3L) None "me" ("line " + string<int64> i) |> live) state)

              let reader =
                  (withHistory.interaction.reader withHistory.readerKey).Layout(60, 4).Scroll(-9)

              let scrolled =
                  withHistory |> apply (ClientAction.SetReader(withHistory.readerKey, reader))

              let privateView = scrolled |> apply (ClientAction.OpenChannelSession alpha.actor_id)
              Expect.equal privateView.active (ActiveSurface.Session alpha.actor_id) "opens member Session"

              Expect.equal
                  (ClientState.desiredSubscription privateView)
                  (Some alpha.actor_id)
                  "subscribes to private records"

              Expect.equal (ClientState.desiredChannelSubscription privateView) (Some "room") "keeps channel subscribed"

              Expect.equal
                  privateView.channelReturn.Value.bookmark
                  (reader.Bookmark())
                  "stores exact transcript bookmark"

              let keptLive =
                  privateView
                  |> note (post snapshot 700L None "me" "while in private Session" |> live)

              let returned = keptLive |> apply ClientAction.ReturnToChannel
              let restored = (returned.interaction.reader returned.readerKey).Layout(60, 4)
              Expect.equal (restored.Bookmark()) (reader.Bookmark()) "restores the scrolled position"
              Expect.equal restored.Entries.Length 19 "channel continued receiving commits"
              let unrelated = privateView |> apply (ClientAction.SelectSession "unrelated")
              Expect.isNone unrelated.channelReturn "unrelated Session clears return link"
              Expect.isNone (ClientState.desiredChannelSubscription unrelated) "retires channel subscription"

          testCase "member and path completions, human sender selection and post refusal stay scoped"
          <| fun () ->
              let snapshot =
                  room [ human "first"; human "second"; agent "reviewer" SessionRunState.Idle ]

              let opened, _ = enter snapshot (baseState ())
              let references = opened |> apply (ClientAction.TypeComposerText "@")
              let id = references.panel.Value.referenceSearch.Value.id

              let candidates, _ =
                  ClientTransition.update 0L (ClientEvent.PathsFound(id, [ "review.fs"; "main.fs" ])) references

              Expect.equal
                  (ClientComposer.referenceCandidates candidates)
                  [ "all"; "first"; "second"; "reviewer"; "review.fs"; "main.fs" ]
                  "member choices precede paths"

              let completed = candidates |> apply (ClientAction.CompleteReference "reviewer")

              Expect.equal
                  (ClientState.composerEditor completed).Text
                  "@reviewer "
                  "one literal token with trailing space"

              let draft =
                  completed
                  |> composer "@reviewer please check"
                  |> apply (ClientAction.ChannelSender "second")

              let sending, effects = act ClientAction.ComposerEnter draft

              let id =
                  channelRequest (ChannelRequest.Post("room", Some "second", "@reviewer please check")) effects

              Expect.equal (ClientState.composerEditor sending).Text "" "clear the submitted revision"
              let restored = refusal id "Could not post." sending
              Expect.equal (ClientState.composerEditor restored).Text "@reviewer please check" "restore after refusal"
              let newer = refusal id "Could not post." (sending |> composer "a newer draft")
              Expect.equal (ClientState.composerEditor newer).Text "a newer draft" "do not overwrite newer typing"

              Expect.equal
                  (newer.recoveredDrafts |> List.map (fun (_, draft) -> draft.editor.Text))
                  [ "@reviewer please check" ]
                  "Alerts retain the refused draft"

              let own =
                  { snapshot with
                      members = [ human "first" ] }

              let sent, effects =
                  opened
                  |> note (Notification.ChannelUpdated own)
                  |> composer "hello"
                  |> act ClientAction.ComposerEnter

              let request = channelRequest (ChannelRequest.Post("room", None, "hello")) effects

              let sent =
                  note (Notification.Channel(request, ChannelReply.Posted(post own 11L None "first" "hello"))) sent

              for updated, reason in
                  [ { own with archived = true }, "This channel is archived."
                    { own with kind = ChannelKind.Dm }, "This DM needs both members." ] do
                  let refused, effects =
                      sent
                      |> note (Notification.ChannelUpdated updated)
                      |> composer "keep"
                      |> act ClientAction.ComposerEnter

                  Expect.isEmpty (sends effects) "refuses before host admission"
                  Expect.equal refused.notice (Some reason) "explains unavailable sender"
                  Expect.equal (ClientState.composerEditor refused).Text "keep" "preserves draft"

              let refused, effects =
                  sent |> composer (String.replicate 8193 "é") |> act ClientAction.ComposerEnter

              Expect.isEmpty (sends effects) "UTF-8 byte limit is checked"
              Expect.stringContains refused.notice.Value "16 KiB" "byte limit appears in feedback"

          testCase "manage replies seed the current server fields and let the title change back"
          <| fun () ->
              let snapshot = room [ human "me" ]

              let loading, effects =
                  listed [ snapshot ] None (baseState ()) |> channel (ChannelAction.Manage "room")

              let id = channelRequest (ChannelRequest.Get "room") effects

              let found =
                  { snapshot with
                      title = "A"
                      ttl_budget = 10
                      archived = true }

              let checkForm current (state: ClientSnapshot) =
                  let panel = state.panel.Value

                  Expect.equal
                      panel.state
                      (PanelState.ChannelDetail(ChannelDetail.Manage current))
                      "server snapshot is baseline"

                  Expect.isNone panel.request "request completed"

                  Expect.equal
                      (DetailForms.channelValues None panel)
                      (Ok(current.title, current.ttl_budget, current.archived))
                      "server values seed every field"

                  Expect.isEmpty (snd (channel ChannelAction.Save state)) "unchanged form does not send an update"

              let detail = note (Notification.Channel(id, ChannelReply.Found found)) loading
              checkForm found detail

              let editing, effects =
                  detail
                  |> field (DetailFieldId.Channel ChannelField.Title) "B"
                  |> channel ChannelAction.Save

              let id =
                  channelRequest (ChannelRequest.Update("room", Some "B", None, None, None)) effects

              let updated =
                  { found with
                      title = "B"
                      ttl_budget = 11 }

              let saved = note (Notification.Channel(id, ChannelReply.Updated updated)) editing
              checkForm updated saved

              let _, effects =
                  saved
                  |> field (DetailFieldId.Channel ChannelField.Title) "A"
                  |> channel ChannelAction.Save

              channelRequest (ChannelRequest.Update("room", Some "A", None, None, None)) effects
              |> ignore

          testCase "a create reply adds the channel to the list after Escape"
          <| fun () ->
              let snapshot = room [ human "me" ]

              let saving, effects =
                  listed [ snapshot ] None (baseState ())
                  |> manage (ChannelAction.Create ChannelKind.Group)
                  |> field (DetailFieldId.Channel ChannelField.Title) "In flight"
                  |> manage ChannelAction.Add
                  |> field (DetailFieldId.ChannelMember ChannelMemberField.Handle) "me"
                  |> manage ChannelAction.Save
                  |> channel ChannelAction.Save

              let id =
                  channelRequest
                      (ChannelRequest.Create(ChannelKind.Group, "In flight", 6, [ ChannelMemberSpec.Human "me" ], None))
                      effects

              let browser = apply ClientAction.Escape saving
              Expect.equal (browserIds browser) [ "room" ] "Escape returns to the existing browser"

              let created =
                  { snapshot with
                      channel_id = "created"
                      title = "In flight" }

              let updated = note (Notification.Channel(id, ChannelReply.Created created)) browser
              Expect.equal (browserIds updated) [ "created"; "room" ] "the late create reply updates the browser"
              Expect.equal updated.panel.Value.scope browser.panel.Value.scope "reply keeps the browser open"

          testCase "management rejects stale trigger, add and save actions"
          <| fun () ->
              let reviewer = agent "reviewer" SessionRunState.Idle
              let snapshot = room [ human "me"; reviewer ]
              let detail = manageRoom snapshot (baseState ())
              let trigger = ChannelAction.TriggerMember(reviewer.actor_id, reviewer.handle)

              for invalid in
                  [ { snapshot with archived = true }
                    { snapshot with
                        kind = ChannelKind.Dm
                        members = [ reviewer ] }
                    { snapshot with
                        members =
                            [ human "me"
                              { reviewer with
                                  state = Some SessionRunState.Closed } ] } ] do
                  let current = note (Notification.ChannelUpdated invalid) detail
                  Expect.isEmpty (snd (channel trigger current)) "the trigger is checked against the live snapshot"

              let adding =
                  detail
                  |> manage ChannelAction.Add
                  |> field (DetailFieldId.ChannelMember ChannelMemberField.Handle) "extra"

              for full in
                  [ { snapshot with kind = ChannelKind.Dm }
                    { snapshot with
                        members = List.init ChannelLimits.maximumMembers (string<int> >> human) } ] do
                  let fullUpdate = note (Notification.ChannelUpdated full)
                  let blocked, effects = detail |> fullUpdate |> channel ChannelAction.Add
                  Expect.equal blocked.panel.Value.state detail.panel.Value.state "cannot open Add at capacity"
                  Expect.isEmpty effects "a full channel issues no add effect"

                  let blocked, effects = adding |> fullUpdate |> channel ChannelAction.Save

                  Expect.equal
                      blocked.panel.Value.notice
                      (Some "This channel is full.")
                      "capacity is checked again on Save"

                  Expect.isEmpty effects "stale add form cannot submit"

              let deleted = note (Notification.ChannelDeleted "room")

              for page in
                  [ detail |> field (DetailFieldId.Channel ChannelField.Title) "New title"
                    adding ] do
                  let blocked, effects = page |> deleted |> channel ChannelAction.Save

                  Expect.equal
                      blocked.panel.Value.notice
                      (Some "This channel was deleted.")
                      "removed channel is explained"

                  Expect.isEmpty effects "deleted channel cannot be updated"

          testCase "reconnect refreshes profiles in an open add-member form"
          <| fun () ->
              let adding =
                  baseState ()
                  |> manageRoom (room [ human "me" ])
                  |> manage ChannelAction.Add
                  |> manage (ChannelAction.MemberSource ChannelMemberSource.Profile)

              let offline, _ =
                  ClientTransition.update 0L (ClientEvent.Disconnected "offline") adding

              let loading, effects = ClientTransition.update 0L ClientEvent.Reconnected offline

              let id =
                  sends effects
                  |> List.pick (function
                      | Request.Profile(id, ProfileRequest.List) -> Some id
                      | _ -> None)

              let ready =
                  note (Notification.Profile(id, ProfileReply.Listed [ "new profile" ])) loading

              Expect.equal
                  ready.panel.Value.state
                  (PanelState.ChannelDetail(ChannelDetail.Add(Some "room", ChannelAddSource.Profile [ "new profile" ])))
                  "the profile reply reaches the reopened form"

          testCase "the palette can jump to the fallback Session while keeping its recovery actions private"
          <| fun () ->
              let initial =
                  baseState ()
                  |> note (Notification.Session(session "private"))
                  |> withPrivateRecovery

              let opened, _ = enter (room [ human "me" ]) initial

              let choices (query: string) state =
                  CommandSuggestions.omni
                      { OmniPaletteState.create () with
                          editor = TextEditor query }
                      state
                  |> CommandCompletion.matches
                  |> List.map _.action

              let actions = choices "private" opened
              Expect.contains actions (ClientAction.SelectSession "private") "the Session is a channel jump target"
              let returned = apply (ClientAction.SelectSession "private") opened
              Expect.equal returned.active initial.active "the jump returns to the private Session"

              for query, action in
                  [ "retry", ClientAction.RetryPending "unconfirmed"
                    "restore", ClientAction.RestoreRecovered "recovered"
                    "copy", ClientAction.CopyRecovered "recovered" ] do
                  Expect.contains (choices query initial) action "the private command is normally suggested"
                  Expect.isFalse (List.contains action (choices query opened)) "the channel hides private recovery"
                  let changed, effects = act action opened
                  Expect.isEmpty effects "a stale private recovery control cannot send or copy"
                  Expect.equal changed.recoveredDrafts opened.recoveredDrafts "a stale control cannot restore the draft"

                  Expect.equal
                      (changed.interaction.editor (EditorKey.Message "private")).Text
                      ""
                      "hidden editor stays empty"

          testCase "group drafts select a Session or Profile coordinator and restore the peer default when removed"
          <| fun () ->
              let sid = "session-reviewer"

              let reviewer =
                  { session sid with
                      profile = Some "reviewer" }

              let workdir = Path.GetTempPath()
              let title = DetailFieldId.Channel ChannelField.Title
              let ttl = DetailFieldId.Channel ChannelField.Ttl
              let handle = DetailFieldId.ChannelMember ChannelMemberField.Handle
              let sessionField = DetailFieldId.ChannelMember ChannelMemberField.Session
              let profileField = DetailFieldId.ChannelMember ChannelMemberField.Profile
              let workdirField = DetailFieldId.ChannelMember ChannelMemberField.Workdir
              let existing = ChannelMemberSpec.Session(sid, None)

              let profile =
                  ChannelMemberSpec.Profile("analyst", workdir, Some "lead", None, None, None)

              let draft =
                  baseState ()
                  |> note (Notification.Session reviewer)
                  |> listed [] None
                  |> manage (ChannelAction.Create ChannelKind.Group)
                  |> field title "Board"
                  |> manage ChannelAction.Add
                  |> field handle "user"
                  |> manage ChannelAction.Save
                  |> manage ChannelAction.Add
                  |> manage (ChannelAction.MemberSource ChannelMemberSource.Session)
                  |> field sessionField sid
                  |> manage ChannelAction.Save
                  |> manage (ChannelAction.ToggleDraftCoordinator(1, existing))

              let user = ChannelMemberSpec.Human "user"

              let expected budget members coordinator =
                  ChannelRequest.Create(ChannelKind.Group, "Board", budget, members, coordinator)

              channel ChannelAction.Save draft
              |> snd
              |> channelRequest (expected 24 [ user; existing ] (Some "reviewer"))
              |> ignore

              let adding, effects =
                  draft
                  |> manage ChannelAction.Add
                  |> channel (ChannelAction.MemberSource ChannelMemberSource.Profile)

              let profiles = sends effects |> List.exactlyOne |> Request.id

              let draft =
                  adding
                  |> note (Notification.Profile(profiles, ProfileReply.Listed [ "analyst" ]))
                  |> field profileField "analyst"
                  |> field workdirField workdir
                  |> field handle "lead"
                  |> manage ChannelAction.Save
                  |> manage (ChannelAction.ToggleDraftCoordinator(2, profile))

              channel ChannelAction.Save draft
              |> snd
              |> channelRequest (expected 24 [ user; existing; profile ] (Some "lead"))
              |> ignore

              let removed = draft |> manage (ChannelAction.RemoveDraftMember(0, user))

              channel ChannelAction.Save removed
              |> snd
              |> channelRequest (expected 24 [ existing; profile ] (Some "lead"))
              |> ignore

              let cleared = removed |> manage (ChannelAction.RemoveDraftMember(1, profile))

              channel ChannelAction.Save cleared
              |> snd
              |> channelRequest (expected 6 [ existing ] None)
              |> ignore

              for accepted in [ 1; 128 ] do
                  cleared
                  |> field ttl (string<int> accepted)
                  |> channel ChannelAction.Save
                  |> snd
                  |> channelRequest (expected accepted [ existing ] None)
                  |> ignore

              for refused in [ "0"; "129"; "bad" ] do
                  let state, effects = cleared |> field ttl refused |> channel ChannelAction.Save
                  Expect.isEmpty (sends effects) "bad TTL never sends a create request"
                  Expect.isSome (state.panel |> Option.bind _.notice) "the field refusal is visible"

          testCase "manage sets and clears coordinator while preserving unsaved fields"
          <| fun () ->
              let reviewer = agent "reviewer" SessionRunState.Idle
              let snapshot = room [ human "me"; reviewer ]
              let title = DetailFieldId.Channel ChannelField.Title
              let form = manageRoom snapshot (baseState ()) |> field title "Unsaved title"
              let action = ChannelAction.ToggleCoordinator(reviewer.actor_id, reviewer.handle)
              let changed, effects = channel action form

              let id =
                  channelRequest (ChannelRequest.Update("room", None, None, None, Some(Some "reviewer"))) effects

              let coordinated =
                  { snapshot with
                      coordinator = Some "reviewer" }

              let form = note (Notification.Channel(id, ChannelReply.Updated coordinated)) changed

              Expect.stringContains
                  (ChannelPanels.memberText coordinated reviewer)
                  "[coord]"
                  "coordinator is marked in the member strip"

              for blocked in
                  [ ChannelAction.ToggleMuted(reviewer.actor_id, reviewer.handle)
                    ChannelAction.RemoveMember(reviewer.actor_id, reviewer.handle) ] do
                  Expect.isEmpty
                      (channel blocked form |> snd |> sends)
                      "an active coordinator cannot be muted or removed"

              let changed, effects = channel action form

              let id =
                  channelRequest (ChannelRequest.Update("room", None, None, None, Some None)) effects

              let form = note (Notification.Channel(id, ChannelReply.Updated snapshot)) changed

              form
              |> channel ChannelAction.Save
              |> snd
              |> channelRequest (ChannelRequest.Update("room", Some "Unsaved title", None, None, None))
              |> ignore

          testCase "channel drawer pages, creates groups and DMs, and manages a live snapshot"
          <| fun () ->
              let snapshot = room [ human "me"; agent "reviewer" SessionRunState.Idle ]
              let browser = listed [ snapshot ] (Some "room") (baseState ())
              let browser, effects = channel (ChannelAction.ListMore "room") browser
              let id = channelRequest (ChannelRequest.List(Some "room", 16)) effects

              let second =
                  { snapshot with
                      channel_id = "second"
                      title = "Second" }

              let browser =
                  note (Notification.Channel(id, ChannelReply.Listed([ second ], None))) browser

              let creating =
                  browser
                  |> manage (ChannelAction.Create ChannelKind.Group)
                  |> field (DetailFieldId.Channel ChannelField.Title) "New group"
                  |> field (DetailFieldId.Channel ChannelField.Ttl) "8"

              let creating =
                  creating
                  |> manage ChannelAction.Add
                  |> field (DetailFieldId.ChannelMember ChannelMemberField.Handle) "me"
                  |> manage ChannelAction.Save

              let saving, effects = channel ChannelAction.Save creating

              let id =
                  channelRequest
                      (ChannelRequest.Create(ChannelKind.Group, "New group", 8, [ ChannelMemberSpec.Human "me" ], None))
                      effects

              let created =
                  { snapshot with
                      channel_id = "new"
                      title = "New group"
                      ttl_budget = 8 }

              let browser = note (Notification.Channel(id, ChannelReply.Created created)) saving

              let creating =
                  browser
                  |> manage (ChannelAction.Create ChannelKind.Dm)
                  |> field (DetailFieldId.Channel ChannelField.Title) "DM"

              let creating, effects = channel ChannelAction.Save creating
              Expect.isEmpty (sends effects) "DM requires exactly two members"

              let creating =
                  creating
                  |> manage (ChannelAction.RemoveDraftMember(99, ChannelMemberSpec.Human "me"))

              let adding =
                  creating
                  |> manage ChannelAction.Add
                  |> field (DetailFieldId.ChannelMember ChannelMemberField.Handle) "me"
                  |> manage ChannelAction.Save
                  |> manage ChannelAction.Add

              let profile, effects =
                  channel (ChannelAction.MemberSource ChannelMemberSource.Profile) adding

              let profileID = sends effects |> List.exactlyOne |> Request.id

              let profile =
                  profile
                  |> note (Notification.Profile(profileID, ProfileReply.Listed [ "reviewer" ]))
                  |> field (DetailFieldId.ChannelMember ChannelMemberField.Profile) "reviewer"

              let picker, effects = channel ChannelAction.ChooseDirectory profile

              let target =
                  match picker.panel.Value.state with
                  | PanelState.PathPicker value -> value
                  | other -> failtestf "Expected directory picker, got %A" other

              Expect.equal
                  target.target.field
                  (PanelField.Detail(DetailFieldId.ChannelMember ChannelMemberField.Workdir))
                  "member directory belongs to the add form"

              Expect.isTrue
                  (effects
                   |> List.exists (function
                       | ClientEffect.ReadPathPicker _ -> true
                       | _ -> false))
                  "loads directory candidates"

              let directory = Path.GetTempPath()

              let creating =
                  picker
                  |> apply ClientAction.ClosePanel
                  |> field (DetailFieldId.ChannelMember ChannelMemberField.Workdir) directory
                  |> field (DetailFieldId.ChannelMember ChannelMemberField.Model) "override"
                  |> manage ChannelAction.Save

              let saving, effects = channel ChannelAction.Save creating

              let id =
                  channelRequest
                      (ChannelRequest.Create(
                          ChannelKind.Dm,
                          "DM",
                          6,
                          [ ChannelMemberSpec.Human "me"
                            ChannelMemberSpec.Profile("reviewer", directory, None, None, Some "override", None) ],
                          None
                      ))
                      effects

              let browser =
                  note
                      (Notification.Channel(
                          id,
                          ChannelReply.Created
                              { snapshot with
                                  channel_id = "dm"
                                  kind = ChannelKind.Dm
                                  title = "DM" }
                      ))
                      saving

              let loading, effects = channel (ChannelAction.Manage "room") browser
              let id = channelRequest (ChannelRequest.Get "room") effects
              let detail = note (Notification.Channel(id, ChannelReply.Found snapshot)) loading

              let _, effects =
                  detail
                  |> note (Notification.Session(session "existing"))
                  |> manage ChannelAction.Add
                  |> manage (ChannelAction.MemberSource ChannelMemberSource.Session)
                  |> field (DetailFieldId.ChannelMember ChannelMemberField.Session) "existing"
                  |> field (DetailFieldId.ChannelMember ChannelMemberField.Handle) "guest"
                  |> channel ChannelAction.Save

              channelRequest
                  (ChannelRequest.AddMember("room", ChannelMemberSpec.Session("existing", Some "guest")))
                  effects
              |> ignore

              let editing, effects =
                  detail
                  |> field (DetailFieldId.Channel ChannelField.Title) "Review renamed"
                  |> field (DetailFieldId.Channel ChannelField.Ttl) "12"
                  |> field (DetailFieldId.Channel ChannelField.Archived) "true"
                  |> channel ChannelAction.Save

              let id =
                  channelRequest
                      (ChannelRequest.Update("room", Some "Review renamed", Some 12, Some true, None))
                      effects

              let changed =
                  { snapshot with
                      title = "Review renamed"
                      ttl_budget = 12
                      archived = true }

              let editing = note (Notification.Channel(id, ChannelReply.Updated changed)) editing
              Expect.equal editing.channels["room"].snapshot changed "live cache updated"
              let openSnapshot = { changed with archived = false }
              let detail = editing |> note (Notification.ChannelUpdated openSnapshot)

              let triggered, effects =
                  channel (ChannelAction.TriggerMember("session-reviewer", "reviewer")) detail

              let id = channelRequest (ChannelRequest.Trigger("room", "reviewer")) effects

              let detail =
                  triggered
                  |> note (Notification.Channel(id, ChannelReply.Triggered("room", "reviewer")))

              let muting, effects =
                  channel (ChannelAction.ToggleMuted("session-reviewer", "reviewer")) detail

              let id = channelRequest (ChannelRequest.SetMuted("room", "reviewer", true)) effects

              let muted =
                  { openSnapshot with
                      members =
                          [ human "me"
                            { agent "reviewer" SessionRunState.Idle with
                                muted = true } ] }

              let detail = note (Notification.Channel(id, ChannelReply.Muted muted)) muting

              let removing, effects =
                  channel (ChannelAction.RemoveMember("session-reviewer", "reviewer")) detail

              let id = channelRequest (ChannelRequest.RemoveMember("room", "reviewer")) effects
              let removed = { muted with members = [ human "me" ] }

              let detail =
                  note (Notification.Channel(id, ChannelReply.MemberRemoved removed)) removing

              Expect.isEmpty
                  (snd (channel (ChannelAction.RemoveMember("session-reviewer", "reviewer")) detail))
                  "stale member actions are inert"

              let adding =
                  detail
                  |> manage ChannelAction.Add
                  |> field (DetailFieldId.ChannelMember ChannelMemberField.Handle) "other"

              let sending, effects = channel ChannelAction.Save adding

              let id =
                  channelRequest (ChannelRequest.AddMember("room", ChannelMemberSpec.Human "other")) effects

              let detail =
                  note
                      (Notification.Channel(
                          id,
                          ChannelReply.MemberAdded
                              { removed with
                                  members = [ human "me"; human "other" ] }
                      ))
                      sending

              let confirming, effects = channel (ChannelAction.ConfirmDelete "room") detail
              Expect.isEmpty effects "confirmation is local"
              let deleting, effects = channel ChannelAction.Save confirming
              let id = channelRequest (ChannelRequest.Delete "room") effects
              let deleted = note (Notification.Channel(id, ChannelReply.Deleted "room")) deleting
              Expect.isFalse (deleted.channels.ContainsKey "room") "deleted channel disappears from the cache"

              Expect.equal (browserIds deleted) [ "dm"; "new"; "second" ] "returns to the live channel list" ]

let private click (presentation: TestPresentation) cancellation key =
    task {
        let! bounds = presentation.WaitForBounds(key, cancellation)
        let x, y = bounds.X + 1, bounds.Y + 1
        presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
    }

let private readUntil (peer: ClientConnectionFixture) (token: CancellationToken) pick =
    let rec next () =
        task {
            let! request = peer.ReadRequest token

            match pick request with
            | Some value -> return value
            | None ->
                match request with
                | Request.Settings(id, SettingsRequest.Get _) ->
                    do! peer.Notify(Notification.Settings(id, SettingsFixtures.defaults), token)
                | _ -> ()

                return! next ()
        }

    next ()

let private exitJourney =
    testList
        "integration"
        [ for mode in [ HostMode.Shared; HostMode.Standalone ] do
              yield
                  testCaseTask (sprintf "%A exit awaits channel post admission and reports refusals" mode)
                  <| fun () ->
                      task {
                          use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                          let token = lifetime.Token
                          use peer = new ClientConnectionFixture(exposeSubscriptions = true)
                          let terminal = TestPresentation(108, 32)
                          let snapshot = room [ human "me" ]

                          let read label pick =
                              task {
                                  use deadline = CancellationTokenSource.CreateLinkedTokenSource token
                                  deadline.CancelAfter(TimeSpan.FromSeconds 5.)

                                  try
                                      return! readUntil peer deadline.Token pick
                                  with :? OperationCanceledException ->
                                      return failtestf "Timed out waiting for %s. Screen:\n%s" label terminal.Screen
                              }

                          let running =
                              TerminalClient.runWith
                                  terminal.Device
                                  terminal.Attach
                                  (fun _ -> Ok())
                                  (Path.GetTempPath())
                                  "private"
                                  peer.Connection
                                  token

                          do!
                              withAsyncCleanup
                                  (fun () ->
                                      task {
                                          do!
                                              peer.Notify(
                                                  Notification.Host { instance = "exit-test"; mode = mode },
                                                  token
                                              )

                                          do! terminal.WaitFor("❯ ", token)
                                          terminal.Push "/channels\r"

                                          let! listId =
                                              read "list request" (function
                                                  | Request.Channel(id, ChannelRequest.List _) -> Some id
                                                  | _ -> None)

                                          do!
                                              peer.Notify(
                                                  Notification.Channel(listId, ChannelReply.Listed([ snapshot ], None)),
                                                  token
                                              )

                                          do! terminal.WaitFor("Review · group", token)
                                          do! terminal.TabToMetric("channels:list", token)
                                          terminal.Push "m"

                                          let! getId =
                                              read "channel details" (function
                                                  | Request.Channel(id, ChannelRequest.Get "room") -> Some id
                                                  | _ -> None)

                                          do!
                                              peer.Notify(
                                                  Notification.Channel(getId, ChannelReply.Found snapshot),
                                                  token
                                              )

                                          do! terminal.WaitFor("Manage channel", token)
                                          do! terminal.TabToMetric("channel-detail:button:detail:open-channel", token)
                                          terminal.Push "\r"

                                          let! subId =
                                              read "channel subscription" (function
                                                  | Request.Channel(id, ChannelRequest.Subscribe(Some "room")) ->
                                                      Some id
                                                  | _ -> None)

                                          do!
                                              peer.Notify(
                                                  Notification.Channel(subId, ChannelReply.Subscribed(Some snapshot)),
                                                  token
                                              )

                                          do! terminal.WaitFor("#Review", token)

                                          let quitWhilePosting text =
                                              task {
                                                  do! terminal.TabToMetric("composer:editor", token)
                                                  terminal.Push(text + "\r")

                                                  let! id =
                                                      read "post request" (function
                                                          | Request.Channel(id,
                                                                            ChannelRequest.Post("room", None, actual)) when
                                                              actual = text
                                                              ->
                                                              Some id
                                                          | _ -> None)

                                                  terminal.Push "\u0010quit\r"

                                                  do!
                                                      terminal.WaitFor(
                                                          "Waiting for message confirmation before closing.",
                                                          token
                                                      )

                                                  Expect.isFalse
                                                      running.IsCompleted
                                                      "writing a channel post alone does not complete the exit"

                                                  return id
                                              }

                                          let! failed = quitWhilePosting "keep this"
                                          do! peer.Notify(problem failed "Post rejected.", token)
                                          do! terminal.WaitFor("Still open because a message was rejected.", token)
                                          do! terminal.WaitFor("keep this", token)
                                          Expect.isFalse running.IsCompleted "post refusal cancels exit"

                                          terminal.Push "\u0003"
                                          let! accepted = quitWhilePosting "leave on confirmation"
                                          let committed = post snapshot 1L None "me" "leave on confirmation"

                                          do!
                                              peer.Notify(
                                                  Notification.Channel(accepted, ChannelReply.Posted committed),
                                                  token
                                              )

                                          if mode = HostMode.Standalone then
                                              let! quit =
                                                  read "host quit" (function
                                                      | Request.QuitAgent id -> Some id
                                                      | _ -> None)

                                              do! peer.Notify(Notification.Quitting quit, token)

                                          do! running.WaitAsync token
                                      })
                                  (fun () ->
                                      task {
                                          lifetime.Cancel()
                                          do! peer.Connection.Close()
                                      })
                      } ]

let private interactions =
    testList
        "integration"
        [ testCaseTask "terminal runtime resubscribes both slots and returns from a member with Alt+Left and /back"
          <| fun () ->
              task {
                  use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 18.)
                  let token = cancellation.Token

                  use second = new ClientConnectionFixture(exposeSubscriptions = true)

                  use first =
                      new ClientConnectionFixture(
                          reconnect = (fun _ -> Task.FromResult(Ok second.Connection)),
                          exposeSubscriptions = true
                      )

                  let view = TestPresentation(132, 34)

                  let running =
                      TerminalClient.runWith
                          view.Device
                          view.Attach
                          (fun _ -> Ok())
                          (Path.GetTempPath())
                          "private"
                          first.Connection
                          token

                  let sessionSubscription target =
                      function
                      | Request.Subscribe(id, actual) when actual = target -> Some id
                      | _ -> None

                  let channelSubscription target =
                      function
                      | Request.Channel(id, ChannelRequest.Subscribe actual) when actual = target -> Some id
                      | _ -> None

                  let listRequest =
                      function
                      | Request.Channel(id, ChannelRequest.List(None, 16)) -> Some id
                      | _ -> None

                  let reviewer = agent "reviewer" SessionRunState.Running
                  let beta = agent "beta" SessionRunState.Running
                  let snapshot = room [ human "me"; human "other"; reviewer; beta ]

                  do!
                      (withAsyncCleanup

                          (fun () ->
                              task {
                                  let! _ = readUntil first token (sessionSubscription (Some "private"))

                                  match! first.ReadRequest token with
                                  | Request.Settings(id, SettingsRequest.Get _) ->
                                      do! first.Notify(Notification.Settings(id, SettingsFixtures.defaults), token)
                                  | request ->
                                      failtestf
                                          "Expected startup settings after the private subscription, got %A"
                                          request

                                  do! view.WaitFor("❯ ", token)
                                  view.Push "/channels\r"
                                  let! id = readUntil first token listRequest

                                  do!
                                      first.Notify(
                                          Notification.Channel(id, ChannelReply.Listed([ snapshot ], None)),
                                          token
                                      )

                                  do! view.WaitFor("Review · group", token)
                                  do! view.TabToMetric("channels:list", token)
                                  view.Push "\r"
                                  let! _ = readUntil first token (sessionSubscription None)
                                  let! id = readUntil first token (channelSubscription (Some "room"))

                                  do!
                                      first.Notify(
                                          Notification.Problem
                                              { id = Some id
                                                session = None
                                                code = ProblemCode.Unavailable
                                                text = "Channel temporarily unavailable." },
                                          token
                                      )

                                  do! view.WaitFor("Channel temporarily unavailable.", token)
                                  view.Push "/channels\r"

                                  let! listId =
                                      readUntil first token (function
                                          | Request.Channel(_, ChannelRequest.Subscribe(Some "room")) ->
                                              failtest "Subscription retried before the channel was reopened."
                                          | request -> listRequest request)

                                  do!
                                      first.Notify(
                                          Notification.Channel(listId, ChannelReply.Listed([ snapshot ], None)),
                                          token
                                      )

                                  do! view.TabToMetric("channels:list", token)
                                  view.Push "\r"
                                  let! retry = readUntil first token (channelSubscription (Some "room"))
                                  Expect.notEqual retry id "explicit reopening uses a fresh subscription request"

                                  do!
                                      first.Notify(
                                          Notification.Channel(retry, ChannelReply.Subscribed(Some snapshot)),
                                          token
                                      )

                                  do! view.WaitFor("#Review", token)
                                  do! view.WaitForAbsent("Channel temporarily unavailable.", token)
                                  do! view.WaitFor("Members", token)
                                  do! view.WaitFor("@reviewer", token)
                                  do! view.WaitFor("As @me", token)
                                  do! click view token "channel:sender"
                                  do! view.WaitFor("As @other", token)

                                  do!
                                      first.Notify(
                                          Notification.ChannelDelta(
                                              "room",
                                              reviewer.actor_id,
                                              reviewer.handle,
                                              "reviewer live"
                                          ),
                                          token
                                      )

                                  do!
                                      first.Notify(
                                          Notification.ChannelDelta("room", beta.actor_id, beta.handle, "beta live"),
                                          token
                                      )

                                  do! view.WaitFor("reviewer live", token)
                                  do! view.WaitFor("beta live", token)

                                  do! view.TabToMetric("conversation", token)
                                  view.Push "\r"
                                  do! view.TabToMetric("composer:editor", token)

                                  Expect.isFalse
                                      (view.ScreenContains "Available in a private Session.")
                                      "Enter on the channel timeline does not request private details"


                                  let pending =
                                      { snapshot with
                                          members =
                                              [ human "me"
                                                human "other"
                                                waiting "reviewer" (approval "review")
                                                waiting "beta" (question "review" "Choose a direction" [ "North" ]) ] }

                                  do! first.Notify(Notification.ChannelUpdated pending, token)
                                  do! view.WaitFor("Authorize shell?", token)
                                  do! view.WaitFor("echo review", token)
                                  do! view.TabToMetric("question:list", token)
                                  view.Push "\u001b[C"
                                  do! view.WaitFor("Choose a direction", token)
                                  let questionButton = PanelControlKey.button PanelKind.Question

                                  do!
                                      click
                                          view
                                          token
                                          (questionButton (PanelButton.StepWaitingMember(beta.actor_id, -1)))

                                  do! view.WaitFor("Authorize shell?", token)

                                  do!
                                      click
                                          view
                                          token
                                          (questionButton (PanelButton.StepWaitingMember(reviewer.actor_id, 1)))

                                  do! view.WaitFor("Choose a direction", token)
                                  do! view.WaitFor("Choose a direction", token)

                                  do!
                                      click
                                          view
                                          token
                                          (questionButton (PanelButton.StepWaitingMember(beta.actor_id, -1)))

                                  do! view.TabToMetric("question:list", token)
                                  view.Push "\r"

                                  let! approvalId =
                                      readUntil first token (function
                                          | Request.Answer(id, sid, "review", _) when sid = reviewer.actor_id ->
                                              Some id
                                          | _ -> None)

                                  do! view.WaitFor("Choose a direction", token)
                                  do! view.TabToMetric("question:list", token)
                                  view.Push "\r"

                                  let! id =
                                      readUntil first token (function
                                          | Request.Answer(id, sid, "review", "North") when sid = beta.actor_id ->
                                              Some id
                                          | _ -> None)

                                  do! first.Notify(Notification.Accepted(id, beta.actor_id, "review", 1L), token)

                                  do!
                                      first.Notify(
                                          Notification.Problem
                                              { id = Some approvalId
                                                session = Some reviewer.actor_id
                                                code = ProblemCode.Refused
                                                text = "Approval could not be recorded." },
                                          token
                                      )

                                  do! view.WaitFor("Authorize shell?", token)
                                  do! view.WaitFor("! Approval could not be recorded.", token)

                                  do!
                                      click
                                          view
                                          token
                                          (questionButton (PanelButton.OpenMemberSession reviewer.actor_id))

                                  let! _ = readUntil first token (sessionSubscription (Some reviewer.actor_id))
                                  do! view.WaitFor("Back to #Review", token)

                                  do!
                                      first.Notify(
                                          post snapshot 41L None "me" "retained during private view" |> live,
                                          token
                                      )

                                  view.Push "\u001b[1;3D"
                                  do! view.WaitFor("retained during private view", token)
                                  do! view.WaitFor("Authorize shell?", token)

                                  do!
                                      click
                                          view
                                          token
                                          (questionButton (PanelButton.OpenMemberSession reviewer.actor_id))

                                  do! view.WaitFor("Back to #Review", token)

                                  first.Disconnect()
                                  do! view.WaitFor("Connection dropped", token)
                                  view.Push "\u0010reconnect\r"
                                  let! _ = readUntil second token (sessionSubscription (Some reviewer.actor_id))
                                  let! id = readUntil second token (channelSubscription (Some "room"))
                                  let latest = { snapshot with latest_seq = 76L }

                                  do!
                                      second.Notify(
                                          Notification.Channel(id, ChannelReply.Subscribed(Some latest)),
                                          token
                                      )

                                  let! id =
                                      readUntil second token (function
                                          | Request.Channel(id, ChannelRequest.History("room", 41L, 16)) -> Some id
                                          | _ -> None)

                                  do!
                                      second.Notify(
                                          history
                                              "room"
                                              [ post snapshot 76L None "other" "restored on reconnect" ]
                                              None
                                              id,
                                          token
                                      )

                                  do! view.WaitForFocusedRegion("composer", token)
                                  view.Push "/back\r"
                                  do! view.WaitFor("restored on reconnect", token)
                                  do! view.WaitFor("#Review", token)

                                  view.Push "/resume\r"

                                  let! id =
                                      readUntil second token (function
                                          | Request.Sessions(id, _) -> Some id
                                          | _ -> None)

                                  let unrelated =
                                      { snapshot = session "unrelated"
                                        activity = ""
                                        priority = 0L
                                        last_activity = 0L }

                                  do!
                                      second.Notify(
                                          Notification.Sessions(
                                              id,
                                              { entries = [ unrelated ]
                                                cursor = None }
                                          ),
                                          token
                                      )

                                  do! view.WaitFor("unrelated", token)
                                  do! view.TabToMetric("sessions:list", token)
                                  view.Push "\r"
                                  let! _ = readUntil second token (sessionSubscription (Some "unrelated"))
                                  let! _ = readUntil second token (channelSubscription None)
                                  do! view.WaitForAbsent("Back to #Review", token)
                              })

                          (fun () ->
                              task {
                                  cancellation.Cancel()
                                  do! running
                              }))
              } ]

let private managementJourney =
    testList
        "integration"
        [ testCaseTask "channel forms pick a real profile directory and confirmation uses a fresh focus target"
          <| fun () ->
              Fixtures.withDirectory "channel-form-" (fun workdir ->
                  task {
                      use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                      use peer = new ClientConnectionFixture()
                      let token = cancellation.Token
                      let terminal = TestPresentation(100, 30)

                      let running =
                          TerminalClient.runWith
                              terminal.Device
                              terminal.Attach
                              (fun _ -> Ok())
                              workdir
                              "main"
                              peer.Connection
                              token

                      let snapshot = room [ human "me"; agent "reviewer" SessionRunState.Idle ]

                      let activate key =
                          task {
                              do! terminal.TabToMetric(key, token)
                              terminal.Push "\r"
                          }

                      let read label pick =
                          task {
                              use deadline = CancellationTokenSource.CreateLinkedTokenSource token
                              deadline.CancelAfter(TimeSpan.FromSeconds 5.)

                              try
                                  return! readUntil peer deadline.Token pick
                              with :? OperationCanceledException ->
                                  return failtestf "Timed out waiting for %s. Screen:\n%s" label terminal.Screen
                          }

                      let request expected =
                          read (sprintf "%A" expected) (function
                              | Request.Channel(id, actual) when actual = expected -> Some id
                              | Request.Channel(_, ChannelRequest.Delete cid) ->
                                  failtestf "Unexpected delete of %s" cid
                              | _ -> None)

                      let respond id reply =
                          peer.Notify(Notification.Channel(id, reply), token)

                      do!
                          (withAsyncCleanup
                              (fun () ->
                                  task {
                                      do! terminal.WaitFor("❯ ", token)
                                      terminal.Push "/channels\r"
                                      let! id = request (ChannelRequest.List(None, 16))
                                      do! respond id (ChannelReply.Listed([ snapshot ], None))
                                      do! terminal.WaitFor("Review · group", token)
                                      do! terminal.WaitForFocusedMetric("channels:list", token)
                                      terminal.Push "m"
                                      let! id = request (ChannelRequest.Get "room")
                                      do! respond id (ChannelReply.Found snapshot)
                                      do! terminal.WaitFor("Manage channel", token)
                                      let memberList = "channel-detail:list"
                                      let add = "channel-detail:button:detail:add-member"
                                      do! terminal.WaitForFocusedMetric(memberList, token)
                                      let! _ = terminal.WaitForBounds(add, token)

                                      do!
                                          peer.Notify(
                                              Notification.ChannelUpdated { snapshot with archived = true },
                                              token
                                          )

                                      do! terminal.WaitForFocusedMetric(memberList, token)

                                      do!
                                          peer.Notify(
                                              Notification.ChannelUpdated { snapshot with kind = ChannelKind.Dm },
                                              token
                                          )

                                      do! terminal.WaitForNoBounds(add, token)
                                      do! peer.Notify(Notification.ChannelUpdated snapshot, token)
                                      let! _ = terminal.WaitForBounds(add, token)

                                      do! terminal.TabToMetric(memberList, token)
                                      terminal.Push "\u001b[Bc"

                                      let! id =
                                          request (
                                              ChannelRequest.Update("room", None, None, None, Some(Some "reviewer"))
                                          )

                                      let coordinated =
                                          { snapshot with
                                              coordinator = Some "reviewer" }

                                      do! respond id (ChannelReply.Updated coordinated)
                                      do! terminal.WaitFor("@reviewer · idle · [coord]", token)
                                      terminal.Push "c"
                                      let! id = request (ChannelRequest.Update("room", None, None, None, Some None))
                                      do! respond id (ChannelReply.Updated snapshot)

                                      let! cleared =
                                          TestWait.Until(
                                              (fun () -> not (terminal.Screen.Contains "[coord]")),
                                              TimeSpan.FromSeconds 3.
                                          )

                                      Expect.isTrue cleared "coordinator badge clears"
                                      terminal.Push "x"
                                      let! id = request (ChannelRequest.RemoveMember("room", "reviewer"))

                                      let removed =
                                          { snapshot with
                                              members = [ human "me" ] }

                                      do! respond id (ChannelReply.MemberRemoved removed)

                                      let! removed =
                                          TestWait.Until(
                                              (fun () -> not (terminal.Screen.Contains "@reviewer")),
                                              TimeSpan.FromSeconds 3.
                                          )

                                      Expect.isTrue removed "removed member leaves the list"

                                      Expect.notEqual
                                          (terminal.FocusedNode |> Option.map _.MetricName)
                                          (Some "channel-detail:button:detail:delete")
                                          "removed button cannot fall back to Delete"

                                      do! activate "channel-detail:button:detail:delete"
                                      do! terminal.WaitFor("private Sessions are preserved", token)

                                      do!
                                          terminal.WaitForFocusedMetric(
                                              "channel-detail:button:detail:cancel-delete",
                                              token
                                          )

                                      terminal.Push "\r"
                                      do! terminal.WaitFor("Manage channel", token)
                                      do! activate add
                                      let saveMember = "channel-detail:button:detail:save-member"
                                      let! _ = terminal.WaitForBounds(saveMember, token)
                                      do! peer.Notify(Notification.ChannelDeleted "room", token)
                                      do! terminal.WaitFor("This channel was deleted.", token)
                                      do! terminal.WaitForNoBounds(saveMember, token)
                                      terminal.Push "\u0003\u0003"
                                      do! terminal.WaitForNoBounds("channel-detail:scroll:content", token)

                                      do! activate "channels:button:detail:new-dm"

                                      do! terminal.WaitForFocusedMetric("channel-detail:list", token)
                                      do! terminal.TabToMetric("channel-detail:entry:detail:channel:title", token)
                                      terminal.Push "Review privately"
                                      do! activate "channel-detail:button:detail:add-member"

                                      do!
                                          terminal.TabToMetric(
                                              "channel-detail:entry:detail:channel-member:handle",
                                              token
                                          )

                                      terminal.Push "me\r"
                                      let formTitle = "channel-detail:entry:detail:channel:title"
                                      let! _ = terminal.WaitForBounds(formTitle, token)

                                      do! activate "channel-detail:button:detail:add-member"
                                      do! terminal.WaitFor("Add channel member", token)
                                      do! activate "channel-detail:button:detail:source:Profile"

                                      let! id =
                                          read "profile list" (function
                                              | Request.Profile(id, ProfileRequest.List) -> Some id
                                              | _ -> None)

                                      do!
                                          peer.Notify(
                                              Notification.Profile(id, ProfileReply.Listed [ "reviewer" ]),
                                              token
                                          )

                                      do! terminal.WaitFor("reviewer", token)
                                      do! activate "channel-detail:list"
                                      do! activate "channel-detail:button:detail:browse:channel-member:workdir"
                                      do! terminal.WaitFor("Select this folder", token)
                                      do! activate "path-picker:button:path-select-folder"
                                      do! terminal.WaitFor("Add channel member", token)
                                      terminal.Push "\u0013"
                                      let! _ = terminal.WaitForBounds(formTitle, token)
                                      do! terminal.TabToMetric(formTitle, token)
                                      terminal.Push "\r"

                                      let! id =
                                          request (
                                              ChannelRequest.Create(
                                                  ChannelKind.Dm,
                                                  "Review privately",
                                                  6,
                                                  [ ChannelMemberSpec.Human "me"
                                                    ChannelMemberSpec.Profile(
                                                        "reviewer",
                                                        workdir,
                                                        None,
                                                        None,
                                                        None,
                                                        None
                                                    ) ],
                                                  None
                                              )
                                          )

                                      do!
                                          respond
                                              id
                                              (ChannelReply.Created
                                                  { snapshot with
                                                      channel_id = "dm"
                                                      title = "Review privately"
                                                      kind = ChannelKind.Dm })

                                      do! terminal.WaitFor("Review privately · dm", token)
                                  })
                              (fun () ->
                                  task {
                                      cancellation.Cancel()
                                      do! running
                                  }))
                  }) ]

let private permissionFocusJourney =
    testList
        "integration"
        [ testCaseTask "Shift+Tab moves focus in a Channel and in local Shell mode"
          <| fun () ->
              task {
                  let initial = baseState ()
                  let snapshot = room [ human "me" ]
                  let opened, _ = enter snapshot initial

                  let channelState =
                      note (live (post snapshot 1L None "me" "Channel timeline")) opened

                  let shellState = apply (ClientAction.SetShellMode true) initial

                  for surface, state in [ "Channel", channelState; "Shell", shellState ] do
                      use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                      let token = cancellation.Token
                      let terminal = TestPresentation(100, 30)
                      let actions = System.Collections.Concurrent.ConcurrentQueue<ClientAction>()

                      let inputs: TerminalClientView.FrameInputs =
                          { columns = 100
                            lines = 30
                            palette = TerminalTheme.createForBackground None
                            pulse = 0
                            dispatch = actions.Enqueue



                            terminalLink = None
                            nextCompanionDisplay = fun display -> display.Next
                            nextCompanionCharacter = None
                            renderAvatar = None }

                      let app, running =
                          startView terminal (fun () -> TerminalClientView.render inputs state) token

                      do!
                          (withAsyncCleanup
                              (fun () ->
                                  task {
                                      do! terminal.TabToMetric("composer:editor", token)
                                      terminal.Push "\u001b[Z"

                                      let! moved =
                                          TestWait.Until(
                                              (fun () ->
                                                  (terminal.FocusedNode |> Option.map _.MetricName)
                                                  <> Some "composer:editor"),
                                              TimeSpan.FromSeconds 3.
                                          )

                                      Expect.isTrue moved (surface + " moves backward from the composer")

                                      Expect.isFalse
                                          (actions
                                           |> Seq.exists (function
                                               | ClientAction.CyclePermissionMode -> true
                                               | _ -> false))
                                          (surface + " leaves permission mode alone")
                                  })

                              (fun () -> stopView app running))
              } ]

let private noticeJourney =
    testList
        "integration"
        [ testCaseTask "exit Alerts describe drafts on other surfaces and keep actions scoped"
          <| fun () ->
              task {
                  use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                  let token = cancellation.Token
                  let initial = baseState () |> withPrivateRecovery
                  let snapshot = room [ human "me" ]
                  let opened, _ = enter snapshot initial

                  let opened =
                      note (live (post snapshot 1L None "me" "Channel timeline marker")) opened

                  let notice = apply (ClientAction.OpenPanel PanelKind.Notice)
                  let terminal = TestPresentation(100, 30)
                  let mutable state = notice initial

                  let inputs: TerminalClientView.FrameInputs =
                      { columns = 100
                        lines = 30
                        palette = TerminalTheme.createForBackground None
                        pulse = 0
                        dispatch = ignore



                        terminalLink = None
                        nextCompanionDisplay = fun display -> display.Next
                        nextCompanionCharacter = None
                        renderAvatar = None }

                  let app, running =
                      startView terminal (fun () -> TerminalClientView.render inputs state) token

                  do!
                      withAsyncCleanup
                          (fun () ->
                              task {
                                  let retry = "notice:button:retry-admission:unconfirmed"
                                  let restore = "notice:button:restore-recovered:recovered"
                                  let! _ = terminal.WaitForBounds(retry, token)
                                  let! _ = terminal.WaitForBounds(restore, token)
                                  state <- apply ClientAction.HandleInterrupt opened
                                  app.Invalidate()
                                  do! terminal.WaitFor("Recovered drafts in other chats.", token)
                                  do! terminal.WaitForNoBounds(retry, token)
                                  do! terminal.WaitForNoBounds(restore, token)
                                  do! terminal.WaitForNoBounds("notice:button:copy-recovered:recovered", token)

                                  let submitted, effects =
                                      opened |> composer "Channel recovery marker" |> act ClientAction.ComposerEnter

                                  let id =
                                      channelRequest
                                          (ChannelRequest.Post("room", None, "Channel recovery marker"))
                                          effects

                                  state <- submitted |> composer "newer typing" |> refusal id "Post refused." |> notice
                                  app.Invalidate()
                                  let! _ = terminal.WaitForBounds("notice:button:restore-recovered:" + id, token)
                                  let! _ = terminal.WaitForBounds("notice:button:copy-recovered:" + id, token)

                                  state <-
                                      state
                                      |> apply (ClientAction.NewSession "another-private")
                                      |> apply ClientAction.HandleInterrupt

                                  app.Invalidate()
                                  do! terminal.WaitFor("channel Review", token)
                                  do! terminal.WaitForNoBounds("notice:button:restore-recovered:" + id, token)
                                  do! terminal.WaitForNoBounds("notice:button:copy-recovered:" + id, token)
                                  return ()
                              })
                          (fun () -> stopView app running)
              } ]

let private existingTests =
    [ unitTests
      interactions
      managementJourney
      noticeJourney
      permissionFocusJourney
      exitJourney ]


module private PanelInteraction =

    open System
    open System.Collections.Generic
    open Expecto
    open Galatea.Protocol
    open Galatea.Terminal
    open Galatea.Tui
    open Galatea.TestSupport

    open Galatea.App.ClientPanelTestFixture

    let tests =
        testList
            "channel gestures/unit"
            [ for key, action in
                  [ "Enter", ChannelAction.Open "room"
                    "m", ChannelAction.Manage "room"
                    "g", ChannelAction.Create ChannelKind.Group
                    "d", ChannelAction.Create ChannelKind.Dm
                    "l", ChannelAction.ListMore "next" ] do
                  testCase ("Channels " + key + " dispatches distinct action")
                  <| fun () -> expectAction key (main PanelKind.Channels) (ClientAction.Channel action) (channels ())
              for key, action in
                  [ "c", ChannelAction.ToggleCoordinator("worker", "worker")
                    "m", ChannelAction.ToggleMuted("worker", "worker")
                    "t", ChannelAction.TriggerMember("worker", "worker")
                    "x", ChannelAction.RemoveMember("worker", "worker")
                    "a", ChannelAction.Add ] do
                  testCase ("member " + key + " binds only on the ListBox")
                  <| fun () ->
                      let state = manage ()
                      expectAction key (main PanelKind.ChannelDetail) (ClientAction.Channel action) state
                      let actions = ResizeArray<ClientAction>()
                      let _, tree = frame 110 40 actions.Add state

                      match (find (main PanelKind.ChannelDetail) tree).Element.Node with
                      | ListBox _ -> ()
                      | _ -> failtest "member list expected"

                      for field in [ ChannelField.Title; ChannelField.Ttl ] do
                          let input =
                              PanelControlKey.entry
                                  PanelKind.ChannelDetail
                                  (PanelField.Detail(DetailFieldId.Channel field))

                          Expect.isFalse
                              (tryPressFocused key input tree)
                              "letters inside scalar inputs never run member operations"

                      Expect.isEmpty actions "typing triggers no member actions"
              for create, width, height in [ false, 80, 24; true, 80, 24; false, 40, 12; true, 40, 12 ] do
                  testCase (
                      sprintf
                          "channel create=%b saves with Ctrl+S and pins scalar fields and actions at %dx%d"
                          create
                          width
                          height
                  )
                  <| fun () ->
                      let state =
                          if create then
                              channels ()
                              |> apply (ClientAction.Channel(ChannelAction.Create ChannelKind.Group))
                          else
                              manage ()

                      let actions = ResizeArray<ClientAction>()
                      let _, tree = frame width height actions.Add state

                      let input =
                          PanelControlKey.entry
                              PanelKind.ChannelDetail
                              (PanelField.Detail(DetailFieldId.Channel ChannelField.Title))

                      Expect.isTrue (tryPressFocused "Ctrl+S" input tree) "direct save from text input"

                      Expect.contains
                          (actions |> Seq.toList |> List.collect actionsOnly)
                          (ClientAction.Channel ChannelAction.Save)
                          "save command"

                      let keybar = find "channel-detail:keybar" tree
                      Expect.isLessThan (find input tree).Bounds.Y keybar.Bounds.Y "scalar field above keybar"
                      Expect.isGreaterThan (find input tree).Clip.Height 0 "field visible"
              for kind in [ ChannelKind.Group; ChannelKind.Dm ] do
                  for members in [ []; [ ChannelMemberSpec.Human "me" ] ] do
                      testCase (
                          sprintf "new %s with %d members puts scalar fields first at 84x24" kind.key members.Length
                      )
                      <| fun () ->
                          let state =
                              channels ()
                              |> apply (ClientAction.Channel(ChannelAction.Create kind))
                              |> panelState (PanelState.ChannelDetail(ChannelDetail.Create(kind, members, None)))

                          let screen, tree = frame 84 24 ignore state

                          let field field =
                              find
                                  (PanelControlKey.entry
                                      PanelKind.ChannelDetail
                                      (PanelField.Detail(DetailFieldId.Channel field)))
                                  tree

                          let title = field ChannelField.Title
                          let budget = field ChannelField.Ttl
                          let list = find (main PanelKind.ChannelDetail) tree
                          let actions = find "channel-detail:actions" tree
                          let keybar = find "channel-detail:keybar" tree

                          Expect.equal title.Bounds.Y ((find "channel-detail:heading" tree).Bounds.Y + 1) "title first"

                          Expect.equal budget.Bounds.Y (title.Bounds.Y + 1) "budget follows title"
                          Expect.stringContains screen "Relay budget (1–128)" "complete budget label"
                          Expect.equal list.Bounds.Y (budget.Bounds.Y + 1) "members follow scalar fields"
                          Expect.equal list.Bounds.Height 1 "one member row without filler"
                          Expect.isLessThan list.Bounds.Y actions.Bounds.Y "members above actions"
                          Expect.equal actions.Bounds.Y (keybar.Bounds.Y - 1) "actions pinned above keybar"
                          Expect.stringContains screen "Add member…" "add action visible"
                          Expect.stringContains screen "Create channel" "create action visible"

                          if members.IsEmpty then
                              Expect.stringContains screen "No members added yet." "specific empty draft hint"
                              Expect.isTrue list.Element.Focusable "empty members retain list focus"

                          expectAction "a" (main PanelKind.ChannelDetail) (ClientAction.Channel ChannelAction.Add) state
              testCase "draft member c/x/a use one list"
              <| fun () ->
                  let spec = ChannelMemberSpec.Session("worker", Some "worker")

                  let state =
                      channels ()
                      |> fun state ->
                          { state with
                              sessions = state.sessions.Add("worker", QueryResponseFixtures.snapshot "worker") }
                      |> apply (ClientAction.Channel(ChannelAction.Create ChannelKind.Group))
                      |> panelState (PanelState.ChannelDetail(ChannelDetail.Create(ChannelKind.Group, [ spec ], None)))

                  for key, action in
                      [ "c", ChannelAction.ToggleDraftCoordinator(0, spec)
                        "x", ChannelAction.RemoveDraftMember(0, spec)
                        "a", ChannelAction.Add ] do
                      expectAction key (main PanelKind.ChannelDetail) (ClientAction.Channel action) state
              for loading in [ false; true ] do
                  for key, kind in [ "g", ChannelKind.Group; "d", ChannelKind.Dm ] do
                      testCase (sprintf "Channels loading=%b routes its first %s through the focused list" loading key)
                      <| fun () ->
                          let state =
                              if loading then
                                  initial () |> openPanel PanelKind.Channels
                              else
                                  channelsWith []

                          let focused = resolveFocused state

                          Expect.equal focused.focusOrigin.key (Some(main PanelKind.Channels)) "list owns initial focus"

                          let screen, tree = frame 110 40 ignore focused

                          if not loading then
                              Expect.stringContains screen "No channels yet." "unfiltered empty note"

                          for kind in [ ChannelKind.Group; ChannelKind.Dm ] do
                              find (PanelControlKey.button PanelKind.Channels (PanelButton.NewChannel kind)) tree
                              |> ignore

                          let created, _ = routeFocused key focused

                          Expect.equal
                              created.panel.Value.state
                              (PanelState.ChannelDetail(ChannelDetail.Create(kind, [], None)))
                              "first key creates"

                          if loading then
                              let replied, _ =
                                  ClientTransition.update
                                      0L
                                      (ClientEvent.Received(
                                          Notification.Channel(
                                              state.panel.Value.request.Value,
                                              ChannelReply.Listed([ room ], None)
                                          )
                                      ))
                                      created

                              Expect.equal replied.panel created.panel "late list reply preserves the channel form"
              for kind, create, field, letters, emptyNote in
                  [ PanelKind.Channels,
                    (fun () ->
                        channelsWith
                            [ room
                              { room with
                                  channel_id = "second"
                                  title = "mgdl" } ]),
                    PanelField.ChannelFilter,
                    "mgdl",
                    "No matching channels." ] do
                  for activate in [ "/"; "Up" ] do
                      for accept in [ "Enter"; "Down" ] do
                          testCase (
                              sprintf
                                  "%A %s filter consumes shortcut letters and %s returns to its list"
                                  kind
                                  activate
                                  accept
                          )
                          <| fun () ->
                              let state = create () |> resolveFocused
                              let screen, tree = frame 110 40 ignore state
                              Expect.stringContains screen "2 items" "heading counts loaded entries"
                              let row = (find (main kind) tree).Bounds.Y
                              let filtering, effects = routeFocused activate state
                              Expect.isEmpty effects "filter opens locally"

                              Expect.equal
                                  filtering.focusOrigin.key
                                  (Some(PanelControlKey.entry kind field))
                                  "filter receives focus"

                              let filtered, effects = typeFocused letters filtering
                              Expect.isEmpty effects "shortcut letters emit no requests"

                              Expect.equal
                                  filtered.panel.Value.scope
                                  state.panel.Value.scope
                                  "no list operation opens a form"

                              Expect.equal
                                  (ClientEditors.pageText filtered.panel.Value field "")
                                  letters
                                  "all letters insert text"

                              let screen, tree = frame 110 40 ignore filtered
                              Expect.stringContains screen "(1/2)" "heading counts matches"
                              Expect.equal (find (main kind) tree).Bounds.Y row "filter does not move rows"
                              let accepted, effects = routeFocused accept filtered
                              Expect.isEmpty effects "local filter acceptance sends no request"
                              Expect.equal accepted.focusOrigin.key (Some(main kind)) "returns to list"
                              let cleared, _ = routeFocused "Esc" accepted

                              Expect.equal
                                  (ClientEditors.pageText cleared.panel.Value field "")
                                  ""
                                  "first Escape clears"

                              Expect.equal cleared.focusOrigin.key (Some(main kind)) "clear restores list focus"
                              Expect.isNone (routeFocused "Esc" cleared |> fst).panel "second Escape closes"

                              let unmatched = typeFocused "unmatched" filtering |> fst
                              let screen, _ = frame 110 40 ignore unmatched
                              Expect.stringContains screen emptyNote "filtered empty note is specific"
                              Expect.stringContains screen "(0/2)" "zero matches retain total" ]


let tests = testList "client channels" (existingTests @ [ PanelInteraction.tests ])
