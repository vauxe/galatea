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
open Galatea.Tui.TerminalClientView
open Galatea.TestSupport

/// Exercise resource admission through the same event loop that owns input and frames.
type private ClientOwner(copy, save) =
    let peer = new ClientConnectionFixture()
    let lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
    let reconnect = new SemaphoreSlim(0, 1)
    let changed = new SemaphoreSlim(0, 1)
    let terminal = TerminalInteractionTests.TestPresentation()

    let owner =
        ClientRun(
            terminal.Device,
            copy,
            save,
            None,
            "/private/tmp",
            "source",
            peer.Connection,
            lifetime,
            reconnect,
            changed
        )

    do owner.Start()

    let ui =
        owner.CreateUi(fun () -> owner.PrepareFrame(fun snapshot -> PreparedFrame(owner, snapshot).Render()))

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

let private avatarPrefs fps =
    { avatar =
        Some
            { Galatea.Avatar.AvatarOptions.Model = "/model.pmx"
              Toons = None
              Materials = None
              Motion = None
              Font = None
              Graphics = Galatea.Avatar.AvatarGraphics.Off
              Glyphs = Galatea.Avatar.AvatarGlyphMode.Full
              Layout = Galatea.Avatar.AvatarStageMode.Split
              Gpu = None
              Lighting = Galatea.Avatar.AvatarLighting.Studio
              RenderFps = fps
              OutputFps = fps } }

let private first = avatarPrefs 30.

let private second = avatarPrefs 45.

let private latest = avatarPrefs 60.

let private settled (client: ClientOwner) =
    waitUntil
        (TimeSpan.FromSeconds 5.)
        (fun () ->
            task {
                let! snapshot = client.Snapshot()
                return snapshot.interaction.preferencesPending.IsNone
            })
        "preference completion reaches its owner"

let tests =
    testList
        "client owner/integration"
        [ testCaseTask "preference saves retain only the latest waiting snapshot while input continues"
          <| fun () ->
              task {
                  use release = new ManualResetEventSlim()
                  let entered = completion ()
                  let writes = ConcurrentQueue<ClientPreferences>()

                  use client =
                      new ClientOwner(
                          (fun _ -> Ok()),
                          (fun value ->
                              writes.Enqueue value

                              if value = first then
                                  entered.TrySetResult() |> ignore
                                  release.Wait() // Deliberately noncooperative synchronous disk fixture.

                              Ok())
                      )

                  try
                      do! client.Invoke(fun run -> run.Act(ClientAction.ChangePreferences(first, true)))
                      do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                      do!
                          client.Invoke(fun run ->
                              run.Act(ClientAction.ChangePreferences(second, true))
                              run.Act(ClientAction.ChangePreferences(latest, true)))

                      client.Push "responsive"

                      do!
                          waitUntil
                              (TimeSpan.FromSeconds 5.)
                              (fun () -> client.Invoke(fun run -> run.CurrentEditor().Text = "responsive"))
                              "input proceeds during a blocked save"
                  finally
                      release.Set()

                  do! settled client

                  Expect.equal
                      (List.ofSeq writes)
                      [ first; latest ]
                      "writes preserve order and replace the waiting snapshot"
              }
          testCaseTask "preference failures retain their operation and a later save succeeds"
          <| fun () ->
              task {
                  use client =
                      new ClientOwner(
                          (fun _ -> Ok()),
                          (fun value -> if value = first then failwith "disk failed" else Ok())
                      )

                  let! operation =
                      client.Invoke(fun run ->
                          run.Act(ClientAction.ChangePreferences(first, true))
                          run.State.interaction.preferencesPending.Value)

                  do! settled client
                  let! failed = client.Snapshot()

                  Expect.equal
                      failed.feedback.conditions[FeedbackOwner.Preferences].occurrence
                      operation
                      "failure correlates with the admitted write"

                  Expect.stringContains
                      failed.interaction.preferencesNotice.Value
                      "disk failed"
                      "the actual failure remains visible"

                  do! client.Invoke(fun run -> run.Act(ClientAction.ChangePreferences(second, true)))
                  do! settled client
                  let! recovered = client.Snapshot()

                  Expect.isFalse
                      (recovered.feedback.conditions.ContainsKey FeedbackOwner.Preferences)
                      "successful retry clears its own failure"
              }
          testCaseTask "preference completion and new actions share the UI owner"
          <| fun () ->
              task {
                  use release = new ManualResetEventSlim()
                  let entered = completion ()

                  use client =
                      new ClientOwner(
                          (fun _ -> Ok()),
                          (fun _ ->
                              entered.TrySetResult() |> ignore
                              release.Wait()
                              Ok())
                      )

                  try
                      do! client.Invoke(fun run -> run.Act(ClientAction.ChangePreferences(first, true)))
                      do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                      let! before = client.Snapshot()
                      do! client.Invoke(fun run -> run.Act(ClientAction.ChangePreferences(second, false)))
                      let! after = client.Snapshot()
                      Expect.isSome before.interaction.preferencesPending "the blocked write owns an identity"
                      Expect.equal after.interaction.preferences second "the next action commits without awaiting IO"
                  finally
                      release.Set()

                  do! settled client
              }
          testCaseTask "closing drops a waiting preference save and rejects its late completion"
          <| fun () ->
              task {
                  use release = new ManualResetEventSlim()
                  let entered, exited = completion (), completion ()
                  let writes = ConcurrentQueue<ClientPreferences>()

                  use client =
                      new ClientOwner(
                          (fun _ -> Ok()),
                          (fun value ->
                              writes.Enqueue value
                              entered.TrySetResult() |> ignore
                              release.Wait()
                              exited.TrySetResult() |> ignore
                              Ok())
                      )

                  try
                      do! client.Invoke(fun run -> run.Act(ClientAction.ChangePreferences(first, true)))
                      do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                      do! client.Invoke(fun run -> run.Act(ClientAction.ChangePreferences(second, true)))
                      do! client.Stop()
                      let final = client.FinalState
                      release.Set()
                      do! exited.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                      Expect.equal (List.ofSeq writes) [ first ] "the waiting save never starts after close"

                      Expect.isTrue
                          (obj.ReferenceEquals(final, client.FinalState))
                          "late IO cannot commit another snapshot"
                  finally
                      release.Set()
              }
          testCaseTask "clipboard admits one operation and close does not await blocked copying"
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
                              Ok()),
                          (fun _ -> Ok())
                      )

                  try
                      do! client.Invoke(fun run -> run.Act(ClientAction.Copy "first"))
                      do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                      do! client.Invoke(fun run -> run.Act(ClientAction.Copy "second"))
                      Expect.equal (List.ofSeq copies) [ "first" ] "busy clipboard cannot launch another helper"
                      do! client.Stop()
                      let final = client.FinalState
                      release.Set()
                      do! exited.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                      Expect.isTrue
                          (obj.ReferenceEquals(final, client.FinalState))
                          "late clipboard completion is suppressed"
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
                                  Ok()),
                          (fun _ -> Ok())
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
