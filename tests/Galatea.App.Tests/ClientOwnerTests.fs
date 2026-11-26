module Galatea.App.ClientOwnerTests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.Tui.TerminalClientRuntime
open Galatea.TestSupport

/// Exercise resource admission through the same event loop that owns input and frames.
type private ClientOwner(copy, ?preferencesPath, ?readPathPicker) =
    let peer = new ClientConnectionFixture()
    let lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
    let reconnect = new SemaphoreSlim(0, 1)
    let changed = new SemaphoreSlim(0, 1)
    let terminal = TerminalInteractionTests.TestPresentation()

    let owner =
        ClientRun(
            terminal.Device,
            (fun _ text _ -> Task.FromResult(copy text |> Result.map (fun () -> ClipboardDelivery.Native))),
            preferencesPath,
            "/private/tmp",
            "source",
            peer.Connection,
            lifetime,
            reconnect,
            changed,
            AvatarView.create,
            ?readPathPicker = readPathPicker
        )

    do owner.Start()
    do owner.LoadPreferences()

    let ui = owner.CreateUi(fun () -> owner.PrepareFrame TerminalClientView.render)

    do owner.Attach(ui, terminal.Attach)
    let running = owner.Run(ui, owner.Receive())

    member _.Invoke(action: ClientRun -> 'T, ?cancellation: CancellationToken) : Task<'T> =
        task {
            let token = defaultArg cancellation lifetime.Token

            let completion =
                TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)

            let! accepted =
                ui.PostAsync(
                    (fun () ->
                        try
                            completion.TrySetResult(action owner) |> ignore
                        with failure ->
                            completion.TrySetException failure |> ignore),
                    token
                )

            Expect.isTrue accepted "live client accepts the operation"
            return! completion.Task.WaitAsync(token)
        }

    member this.Snapshot(?cancellation) =
        this.Invoke((fun run -> run.State), ?cancellation = cancellation)

    member _.Terminal = terminal
    member _.Push text = terminal.Push text
    member _.Notify event = peer.Notify(event, lifetime.Token)

    member _.Focus(key) =
        terminal.TabToMetric(key, lifetime.Token)

    member _.Stop() =
        task {
            lifetime.Cancel()
            do! running.WaitAsync(TimeSpan.FromSeconds 5.)
        }

    member _.FinalState =
        Expect.isTrue running.IsCompleted "read the final snapshot after the owner stops"
        owner.State

    interface IAsyncDisposable with
        member this.DisposeAsync() =
            ValueTask(
                task {
                    try
                        do! this.Stop()
                    finally
                        (peer :> IDisposable).Dispose()
                        lifetime.Dispose()
                        reconnect.Dispose()
                        changed.Dispose()
                }
                :> Task
            )

let private completion () =
    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

let tests =
    testList
        "client owner/integration"
        [ testCaseTask "clipboard output pipe IOException cannot replace the helper result"
          <| fun () ->
              task {
                  use stream =
                      { new MemoryStream() with
                          override _.CopyToAsync(_, _, _) =
                              Task.FromException(IOException "pipe closed during teardown") }

                  let result = Error "helper exited with code 1"
                  do! ClientClipboard.drainOutput stream CancellationToken.None
                  Expect.equal result (Error "helper exited with code 1") "the original outcome is returned after drain"
              }
          testCaseTask
              "path picker keeps controls stable, recovers from read failures, and cancels superseded or closed reads"
          <| fun () ->
              task {
                  use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                  let firstRead, firstCanceled = completion (), completion ()
                  let lastRead, lastCanceled = completion (), completion ()
                  let directory = Path.Combine(Path.GetTempPath(), "galatea-owner-picker")

                  let folder =
                      { path = Path.Combine(directory, "assets")
                        name = "assets"
                        kind = PathEntryKind.Directory
                        hidden = false }

                  let file =
                      { path = Path.Combine(directory, "avatar.pmx")
                        name = "avatar.pmx"
                        kind = PathEntryKind.File
                        hidden = false }

                  let listing directory entries =
                      Ok(
                          PathPickerReadResult.Directory(
                              { directory = directory
                                entries = entries
                                truncated = false },
                              None
                          )
                      )

                  let blockingRead
                      (token: CancellationToken)
                      (started: TaskCompletionSource<unit>)
                      (canceled: TaskCompletionSource<unit>)
                      =
                      started.SetResult()

                      if not (token.WaitHandle.WaitOne(TimeSpan.FromSeconds 5.)) then
                          failtest "the filesystem read did not receive cancellation"

                      canceled.SetResult()
                      token.ThrowIfCancellationRequested()
                      listing directory []

                  let mutable visits = 0

                  let read request token =
                      match request with
                      | PathPickerRead.Start _ -> blockingRead token firstRead firstCanceled
                      | PathPickerRead.Home ->
                          visits <- visits + 1

                          match visits with
                          | 1 -> raise (Security.SecurityException("fixture rejected metadata access"))
                          | _ -> listing folder.path []
                      | PathPickerRead.List path when path = directory -> listing directory [ folder; file ]
                      | PathPickerRead.List _ -> blockingRead token lastRead lastCanceled
                      | _ -> failtestf "Unexpected request %A" request

                  use client = new ClientOwner((fun _ -> Ok()), readPathPicker = read)
                  let terminal = client.Terminal
                  let button = PanelControlKey.button PanelKind.PathPicker
                  let field = PanelField.Avatar AvatarSettingField.Model

                  let act action =
                      client.Invoke(fun run -> run.Act action)

                  let browse action = act (ClientAction.PathPicker action)
                  let shown text = terminal.WaitFor(text, deadline.Token)

                  let controls =
                      [ PanelButton.PathClear
                        PanelButton.PathHome
                        PanelButton.PathHidden
                        PanelButton.PathAllFiles ]

                  let bounds () =
                      task {
                          let! positions =
                              controls
                              |> List.map (fun control -> terminal.WaitForBounds(button control, deadline.Token))
                              |> Task.WhenAll

                          return positions
                      }

                  do! act (ClientAction.OpenAvatarSettings AvatarSettingField.Model)
                  do! act (ClientAction.BrowseSetting field)
                  do! firstRead.Task.WaitAsync deadline.Token
                  do! shown "Reading local filesystem"
                  let! loading = bounds ()

                  Expect.equal (loading |> Array.map _.Y |> Set.ofArray |> Set.count) 1 "controls share one row"

                  do! browse PathPickerAction.Home
                  do! firstCanceled.Task.WaitAsync deadline.Token
                  do! shown "fixture rejected metadata access"
                  let! failed = bounds ()
                  Expect.equal failed loading "the error row leaves control bounds unchanged"

                  do! browse PathPickerAction.Home
                  do! shown "No entries match."
                  let! empty = bounds ()
                  Expect.equal empty loading "empty and loading states use the same control bounds"

                  let tree = PathPicker.listKey.terminalKey
                  do! terminal.WaitForFocusedMetric(tree, deadline.Token)
                  Expect.equal terminal.FocusedListItem (Some "../") "an empty directory selects its parent row"
                  let! parentRow = terminal.WaitForBounds(tree, deadline.Token)
                  let x, y = parentRow.X + 1, parentRow.Y + 1
                  client.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
                  do! shown "avatar.pmx"
                  do! terminal.WaitForFocusedMetric(tree, deadline.Token)
                  let! populated = bounds ()
                  Expect.equal populated loading "clicking the parent opens its listing without moving the action bar"

                  do! browse PathPickerAction.Home
                  do! shown "No entries match."
                  Expect.equal terminal.FocusedListItem (Some "../") "empty navigation selects the parent again"
                  client.Push "\r"
                  do! shown "avatar.pmx"

                  do! browse PathPickerAction.ToggleHidden
                  do! browse PathPickerAction.ToggleAllFiles
                  do! shown "Hide dotfiles"
                  do! shown "Matching files"
                  let! toggled = bounds ()
                  Expect.equal toggled loading "toggle labels leave control bounds unchanged"

                  client.Push "\u001b[B"

                  let! selectedFile =
                      TestWait.Until(
                          (fun () ->
                              terminal.FocusedListItem
                              |> Option.exists (fun item -> item.Contains("avatar.pmx"))),
                          TimeSpan.FromSeconds 3.
                      )

                  Expect.isTrue selectedFile "highlight has moved from the folder to the file"
                  let! fileSelected = bounds ()
                  Expect.equal fileSelected loading "switching the selected entry leaves control bounds unchanged"

                  do! browse (PathPickerAction.Activate folder.path)
                  do! lastRead.Task.WaitAsync deadline.Token
                  do! act ClientAction.ClosePanel
                  do! lastCanceled.Task.WaitAsync deadline.Token
                  do! shown "Choose a PMX model"
              }

          testCaseTask "unexpected preference save failures release the pending edit and allow retry"
          <| fun () ->
              task {
                  let path = Path.Combine(Path.GetTempPath(), "tui\u0000.json")
                  use client = new ClientOwner((fun _ -> Ok()), preferencesPath = path)
                  let field = PanelField.Avatar AvatarSettingField.Model
                  let model = Path.Combine(Path.GetTempPath(), "avatar.pmx")

                  let preferences: ClientPreferences =
                      { ClientPreferences.defaults with
                          avatar = Some(AvatarSettingFields.defaultsForModel model) }

                  let error =
                      Expect.throwsC (fun () -> ClientPreferences.save path preferences |> ignore) (fun failure ->
                          Expect.isTrue (failure :? ArgumentException) "fixture reaches the worker exception boundary"
                          failure.Message)

                  let! initial = client.Snapshot()
                  let owner = FeedbackOwner.Local("source", ClientOperation.Preferences)

                  Expect.stringContains
                      initial.feedback.conditions[owner].text
                      error
                      "startup failure is attributed to preferences"

                  do!
                      client.Invoke(fun run ->
                          run.Act(ClientAction.OpenAvatarSettings AvatarSettingField.Model)
                          run.Act(ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.EditSetting(field, model))))

                  for _ in 1..2 do
                      let! id =
                          client.Invoke(fun run ->
                              run.Act ClientAction.SubmitInlineSetting
                              run.State.preferencesPending.Value.operation)

                      do!
                          waitUntil
                              (TimeSpan.FromSeconds 5.)
                              (fun token ->
                                  task {
                                      let! state = client.Snapshot(token)
                                      return state.preferencesPending.IsNone
                                  })
                              ("preference save " + id + " completes")

                      let! state = client.Snapshot()
                      Expect.equal state.preferences ClientPreferences.defaults "failed save preserves preferences"
                      Expect.equal state.panel.Value.settingField (Some field) "failed save keeps the editor open"
                      Expect.stringContains state.notice.Value error "worker exception is visible"
              }
          testCaseTask "Escape and Ctrl+C clear the focused panel filter before closing it"
          <| fun () ->
              task {
                  use client = new ClientOwner(fun _ -> Ok())

                  let waitFor (predicate: ClientSnapshot -> bool) message =
                      let elapsed = Diagnostics.Stopwatch.StartNew()

                      let rec check () =
                          task {
                              let! snapshot = client.Snapshot()

                              if not (predicate snapshot) then
                                  if elapsed.Elapsed > TimeSpan.FromSeconds 3. then
                                      failtest message

                                  do! Task.Delay 20
                                  return! check ()
                          }

                      check ()

                  for kind, field in
                      [ PanelKind.Settings, PanelField.SettingsFilter
                        PanelKind.Search, PanelField.Query
                        PanelKind.Tools, PanelField.CapabilityQuery
                        PanelKind.Sessions, PanelField.SessionQuery ] do
                      for key in [ "\u001b"; "\u0003" ] do
                          do! client.Invoke(fun run -> run.Act(ClientAction.OpenPanel kind))
                          do! client.Focus(PanelControlKey.entry kind field)
                          client.Push "test filter"

                          do!
                              waitFor
                                  (fun state -> ClientState.pageText field "" state = "test filter")
                                  "the editor receives typing"

                          client.Push key

                          do!
                              waitFor
                                  (fun state ->
                                      (state.panel |> Option.map _.name) = Some kind
                                      && ClientState.pageText field "" state = "")
                                  "the first key clears the filter and leaves its panel open"

                          client.Push key
                          do! waitFor (fun state -> state.panel.IsNone) "the next key closes the panel"
              }

          testCaseTask "deferred retained copy reports helper failure to its originating Session"
          <| fun () ->
              task {
                  let copies = ConcurrentQueue<string>()

                  use client =
                      new ClientOwner(fun text ->
                          copies.Enqueue text
                          Error "clipboard unavailable")

                  let session =
                      { QueryResponseFixtures.snapshot "s" with
                          selector = "source" }

                  let parent = HistoryResponseFixtures.user "s" "prompt" None 1L "question"

                  let reply =
                      { session = "s"
                        id = "reply"
                        parent = Some parent.id
                        sequence = 2L
                        body =
                          MessageContent.Assistant(
                              { parts = [ HistoryPart.Text "preview" ]
                                part_count = 1
                                complete = false },
                              None,
                              []
                          ) }

                  do! client.Notify(Notification.Session session)
                  do! client.Notify(Notification.Message parent)
                  do! client.Notify(Notification.Message reply)

                  do!
                      waitUntil
                          (TimeSpan.FromSeconds 5.)
                          (fun token ->
                              task {
                                  let! state = client.Snapshot(token)
                                  return state.conversations["source"].items.ContainsKey "stream:prompt"
                              })
                          "the originating conversation receives the retained reply"

                  let! readId =
                      client.Invoke(fun run ->
                          run.Act(ClientAction.CopyItem("stream:prompt", CopyContent.Record RecordField.Text))

                          let id =
                              run.State.pending
                              |> Map.toSeq
                              |> Seq.pick (fun (id, pending) -> pending.recordRead |> Option.map (fun _ -> id))

                          run.Act(ClientAction.NewSession "elsewhere")
                          id)

                  do!
                      client.Notify(
                          Notification.History(
                              readId,
                              HistoryReply.RecordText
                                  { record = RecordId.create reply.id
                                    field = RecordField.Text
                                    range_start = 0L
                                    range_end = 9L
                                    total_bytes = 9L
                                    complete = true
                                    text = "full text" }
                          )
                      )

                  let owner = FeedbackOwner.Local("source", ClientOperation.Copy)

                  do!
                      waitUntil
                          (TimeSpan.FromSeconds 5.)
                          (fun token ->
                              task {
                                  let! state = client.Snapshot(token)
                                  return state.feedback.conditions.ContainsKey owner
                              })
                          "the clipboard helper failure reaches the originating Session"

                  let! failed = client.Snapshot()
                  Expect.equal failed.selected "elsewhere" "copy completion leaves the active Session alone"
                  Expect.equal (List.ofSeq copies) [ "full text" ] "the clipboard helper receives the complete text"

                  Expect.equal
                      failed.feedback.conditions[owner].target
                      (Some "source")
                      "the failure is scoped to the source"

                  Expect.isFalse
                      (failed.feedback.conditions.ContainsKey(FeedbackOwner.Local("elsewhere", ClientOperation.Copy)))
                      "the active Session owns no clipboard failure"
              }

          testCaseTask "clipboard admits one operation and shutdown joins it"
          <| fun () ->
              task {
                  use release = new ManualResetEventSlim()
                  let entered, exited = completion (), completion ()
                  let copies = ConcurrentQueue<string>()

                  use client =
                      new ClientOwner(
                          (fun text ->
                              copies.Enqueue text
                              entered.TrySetResult() |> ignore
                              release.Wait()
                              exited.TrySetResult() |> ignore
                              Ok())
                      )

                  try
                      do! client.Invoke(fun run -> run.Act(ClientAction.Copy "first"))
                      do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                      do! client.Invoke(fun run -> run.Act(ClientAction.Copy "second"))
                      Expect.equal (List.ofSeq copies) [ "first" ] "busy clipboard cannot launch another helper"
                      let stopping = client.Stop()
                      Expect.isFalse stopping.IsCompleted "shutdown waits for an admitted clipboard helper"
                      release.Set()
                      do! stopping
                      Expect.isTrue exited.Task.IsCompleted "the clipboard helper completes before shutdown"

                      Expect.isSome
                          client.FinalState.interaction.clipboardPending
                          "the stopped UI receives no late completion"
                  finally
                      release.Set()
              }
          testCaseTask "clipboard failure retains its origin and releases admission for retry"
          <| fun () ->
              task {
                  let mutable count = 0

                  use client =
                      new ClientOwner(
                          (fun _ ->
                              if Interlocked.Increment(&count) = 1 then
                                  Error "clipboard failed"
                              else
                                  Ok())
                      )

                  let! pending =
                      client.Invoke(fun run ->
                          run.Act(ClientAction.Copy "first")
                          run.State.interaction.clipboardPending.Value)

                  let operation, target = pending.operation, pending.target

                  do!
                      waitUntil
                          (TimeSpan.FromSeconds 5.)
                          (fun token ->
                              task {
                                  let! snapshot = client.Snapshot(token)
                                  return snapshot.interaction.clipboardPending.IsNone
                              })
                          "clipboard failure reaches its owner"

                  let! failed = client.Snapshot()

                  let failure =
                      failed.feedback.conditions[FeedbackOwner.Local(target, ClientOperation.Copy)]

                  Expect.equal
                      (failure.occurrence, failure.target, failure.text)
                      (operation, Some target, "clipboard failed")
                      "failure retains operation and origin"

                  do! client.Invoke(fun run -> run.Act(ClientAction.Copy "retry"))

                  do!
                      waitUntil
                          (TimeSpan.FromSeconds 5.)
                          (fun token ->
                              task {
                                  let! snapshot = client.Snapshot(token)
                                  return snapshot.interaction.clipboardPending.IsNone
                              })
                          "retry reaches completion"

                  let! recovered = client.Snapshot()
                  Expect.equal count 2 "the busy flag is released after failure"

                  Expect.isFalse
                      (recovered.feedback.conditions.ContainsKey(FeedbackOwner.Local(target, ClientOperation.Copy)))
                      "retry clears only its own failure"
              } ]
