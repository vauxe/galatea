module Galatea.App.ClientOwnerTests

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.Tui.TerminalClientRuntime
open Galatea.TestSupport

/// Exercise resource admission through the same event loop that owns input and frames.
type private ClientOwner(copy) =
    let peer = new ClientConnectionFixture()
    let lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
    let reconnect = new SemaphoreSlim(0, 1)
    let changed = new SemaphoreSlim(0, 1)
    let terminal = TerminalInteractionTests.TestPresentation()

    let owner =
        ClientRun(terminal.Device, copy, None, "/private/tmp", "source", peer.Connection, lifetime, reconnect, changed)

    do owner.Start()

    let ui = owner.CreateUi(fun () -> owner.PrepareFrame TerminalClientView.render)

    do owner.Attach(ui, terminal.Attach)
    let running = owner.Run(ui, owner.Receive())

    member _.Invoke(action: ClientRun -> 'T) : Task<'T> =
        task {
            let completion =
                TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)

            let! accepted =
                ui.PostAsync(
                    (fun () ->
                        try
                            completion.TrySetResult(action owner) |> ignore
                        with failure ->
                            completion.TrySetException failure |> ignore),
                    lifetime.Token
                )

            Expect.isTrue accepted "live client accepts the operation"
            return! completion.Task.WaitAsync(lifetime.Token)
        }

    member this.Snapshot() = this.Invoke(fun run -> run.State)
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
        [ testCaseTask "Escape and Ctrl+C clear the focused panel filter before closing it"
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
                        PanelKind.Sessions, PanelField.SessionQuery
                        PanelKind.Sessions, PanelField.DirectoryFilter ] do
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
                          (fun () ->
                              task {
                                  let! state = client.Snapshot()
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
                          (fun () ->
                              task {
                                  let! state = client.Snapshot()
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
                          (fun () ->
                              task {
                                  let! snapshot = client.Snapshot()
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
                          (fun () ->
                              task {
                                  let! snapshot = client.Snapshot()
                                  return snapshot.interaction.clipboardPending.IsNone
                              })
                          "retry reaches completion"

                  let! recovered = client.Snapshot()
                  Expect.equal count 2 "the busy flag is released after failure"

                  Expect.isFalse
                      (recovered.feedback.conditions.ContainsKey(FeedbackOwner.Local(target, ClientOperation.Copy)))
                      "retry clears only its own failure"
              } ]
