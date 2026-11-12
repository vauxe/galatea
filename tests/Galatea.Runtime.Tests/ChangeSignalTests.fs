module Galatea.Runtime.ChangeSignalTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport

let tests =
    testList
        "change signal/unit"
        [ testCaseTask "a change during sampling cannot be lost"
          <| fun () ->
              task {
                  let signal = ChangeSignal()
                  let mutable sampled = false

                  let waiting =
                      signal.WaitUntil(
                          (fun () ->
                              if sampled then
                                  Some 42
                              else
                                  sampled <- true
                                  signal.Pulse()
                                  None),
                          CancellationToken.None
                      )

                  let! result = waiting.WaitAsync(TimeSpan.FromSeconds 2.)
                  Expect.equal result 42 "the waiter resamples the generation completed during its first sample"
              }
          testCaseTask "waiters independently sample coalesced changes"
          <| fun () ->
              task {
                  let signal = ChangeSignal()
                  let mutable version = 0

                  let first =
                      signal.WaitUntil(
                          (fun () -> if Volatile.Read(&version) >= 1 then Some "first" else None),
                          CancellationToken.None
                      )

                  let second =
                      signal.WaitUntil(
                          (fun () -> if Volatile.Read(&version) >= 2 then Some "second" else None),
                          CancellationToken.None
                      )

                  Volatile.Write(&version, 1)
                  signal.Pulse()
                  let! one = first.WaitAsync(TimeSpan.FromSeconds 2.)
                  Expect.equal one "first" "one predicate can finish independently"
                  Expect.isFalse second.IsCompleted "a pulse does not satisfy another predicate"
                  Volatile.Write(&version, 2)
                  signal.Pulse()
                  signal.Pulse()
                  let! two = second.WaitAsync(TimeSpan.FromSeconds 2.)
                  Expect.equal two "second" "coalesced pulses retain authoritative state"
              }
          testCaseTask "cancelling one waiter leaves the signal usable"
          <| fun () ->
              task {
                  let signal = ChangeSignal()
                  use cancelled = new CancellationTokenSource()
                  let abandoned = signal.WaitUntil((fun () -> None: unit option), cancelled.Token)
                  let mutable ready = false

                  let remaining =
                      signal.WaitUntil(
                          (fun () -> if Volatile.Read(&ready) then Some() else None),
                          CancellationToken.None
                      )

                  cancelled.Cancel()
                  do! throwsTask<OperationCanceledException> (fun () -> abandoned) "the caller owns its cancellation"
                  Volatile.Write(&ready, true)
                  signal.Pulse()
                  do! remaining.WaitAsync(TimeSpan.FromSeconds 2.)
              } ]
