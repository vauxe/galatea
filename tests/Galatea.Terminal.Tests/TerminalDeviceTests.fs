module Galatea.Terminal.TerminalDeviceTests

open System
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport

type private InputPipe() =
    let descriptors = Array.zeroCreate<int> 2
    let mutable closed = false
    do Expect.equal (Libc.pipe descriptors) 0 "create a real Unix input pipe"
    member _.Input = descriptors[0]

    member _.Write text =
        let bytes = Encoding.UTF8.GetBytes(text: string)

        Expect.equal
            (Libc.writeBytes (descriptors[1], bytes, unativeint bytes.Length))
            (nativeint bytes.Length)
            "write input"

    member _.CloseOutput() =
        if not closed then
            closed <- true
            Libc.close descriptors[1] |> ignore

    interface IDisposable with
        member this.Dispose() =
            this.CloseOutput()
            Libc.close descriptors[0] |> ignore

let private cancelled (pending: Task<byte array>) =
    throwsTask<OperationCanceledException>
        (fun () ->
            task {
                let! _ = pending.WaitAsync(TimeSpan.FromSeconds 2.)
                return ()
            })
        "a cancelled read wakes without input"

let tests =
    testList
        "terminal device.integration"
        [ testCaseTask "wake pulses preserve a pending read and input arrives immediately"
          <| fun () ->
              task {
                  use input = new InputPipe()
                  use reader = new TerminalReader(input.Input)
                  let pending = reader.Read CancellationToken.None

                  for _ in 1..10000 do
                      reader.Wake()

                  do! Task.Delay 80
                  Expect.isFalse pending.IsCompleted "resize wakeups are not EOF or synthetic input"
                  input.Write "界👩‍💻"
                  let! bytes = pending.WaitAsync(TimeSpan.FromSeconds 2.)
                  Expect.equal (Encoding.UTF8.GetString bytes) "界👩‍💻" "input is unchanged"
              }
          testCaseTask "cancelling idle input allows a later read"
          <| fun () ->
              task {
                  use input = new InputPipe()
                  use reader = new TerminalReader(input.Input)
                  use cancellation = new CancellationTokenSource()
                  let pending = reader.Read cancellation.Token
                  do! Task.Delay 80
                  cancellation.Cancel()
                  do! cancelled pending
                  let next = reader.Read CancellationToken.None
                  input.Write "next"
                  let! bytes = next.WaitAsync(TimeSpan.FromSeconds 2.)
                  Expect.equal (Encoding.UTF8.GetString bytes) "next" "cancelled reads do not steal later input"
              }
          testCaseTask "shutdown joins an idle native read and is idempotent"
          <| fun () ->
              task {
                  use input = new InputPipe()
                  use reader = new TerminalReader(input.Input)
                  let pending = reader.Read CancellationToken.None
                  do! Task.Delay 80
                  do! Task.Run(Action(fun () -> (reader :> IDisposable).Dispose())).WaitAsync(TimeSpan.FromSeconds 2.)
                  do! cancelled pending
                  (reader :> IDisposable).Dispose()
              }
          testCaseTask "already cancelled reads leave waiting input untouched"
          <| fun () ->
              task {
                  use input = new InputPipe()
                  use reader = new TerminalReader(input.Input)
                  input.Write "retained"
                  do! cancelled (reader.Read(CancellationToken(true)))
                  let! bytes = (reader.Read CancellationToken.None).WaitAsync(TimeSpan.FromSeconds 2.)
                  Expect.equal (Encoding.UTF8.GetString bytes) "retained" "cancellation wins before consuming input"
              }
          testCaseTask "closing the input descriptor's peer reports EOF"
          <| fun () ->
              task {
                  use input = new InputPipe()
                  use reader = new TerminalReader(input.Input)
                  let pending = reader.Read CancellationToken.None
                  input.CloseOutput()
                  let! bytes = pending.WaitAsync(TimeSpan.FromSeconds 2.)
                  Expect.isEmpty bytes "real EOF completes the read"
              }
          testCase "a disposed device cannot restart"
          <| fun () ->
              use device = new UnixTerminalDevice()
              (device :> IDisposable).Dispose()

              Expect.throwsT<ObjectDisposedException>
                  (fun () -> (device :> ITerminalDevice).Start())
                  "dispose ends ownership" ]
