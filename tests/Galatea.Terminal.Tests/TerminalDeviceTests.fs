module Galatea.Terminal.TerminalDeviceTests

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport

[<DllImport("libc", EntryPoint = "fcntl", SetLastError = true)>]
extern int private fcntlGet(int descriptor, int command)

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

let runPtyProbe () =
    task {
        use terminal = new UnixTerminalDevice()
        let device = terminal :> ITerminalDevice

        let resized =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        use _subscription =
            device.Resized.Subscribe(fun () -> resized.TrySetResult() |> ignore)

        Expect.equal device.Size (struct (113, 47)) "initial PTY size"
        device.Start()
        let pending = device.Read CancellationToken.None
        device.Write("R", CancellationToken.None)

        do! resized.Task.WaitAsync(TimeSpan.FromSeconds 5.)
        Expect.equal device.Size (struct (97, 35)) "PTY size after SIGWINCH"

        let! bytes = pending.WaitAsync(TimeSpan.FromSeconds 5.)
        Expect.equal bytes [| byte 'x' |] "raw input arrives without a newline"

        use cancellation = new CancellationTokenSource()
        let pending = device.Read cancellation.Token
        cancellation.Cancel()
        do! cancelled pending
        device.Stop()
    }

let private verifyPty () =
    task {
        let script =
            """
import fcntl
import os
import pty
import select
import signal
import struct
import subprocess
import sys
import termios

master, slave = pty.openpty()
try:
    original = termios.tcgetattr(slave)
    assert original[3] & termios.ICANON, "expected a canonical PTY before Start"
    fcntl.ioctl(slave, termios.TIOCSWINSZ, struct.pack("HHHH", 47, 113, 1234, 5678))

    with subprocess.Popen(sys.argv[1:], stdin=slave, stdout=slave) as child:
        try:
            assert select.select([master], [], [], 12)[0], "terminal probe did not become ready"
            assert os.read(master, 1) == b"R", "unexpected terminal probe output"
            assert not termios.tcgetattr(slave)[3] & termios.ICANON, "Start must enable raw input"

            fcntl.ioctl(slave, termios.TIOCSWINSZ, struct.pack("HHHH", 35, 97, 0, 0))
            child.send_signal(signal.SIGWINCH)
            os.write(master, b"x")

            code = child.wait(timeout=10)
            assert code == 0, f"terminal probe exited with {code}"
            restored = termios.tcgetattr(slave)
            # Darwin can set PENDIN when returning to canonical mode.
            pendin = getattr(termios, "PENDIN", 0)
            original[3] &= ~pendin
            restored[3] &= ~pendin
            assert restored == original, (
                f"terminal settings were not restored: original={original!r}, restored={restored!r}"
            )
        finally:
            if child.poll() is None:
                child.kill()
finally:
    os.close(slave)
    os.close(master)
"""

        let info =
            ProcessStartInfo("python3", UseShellExecute = false, RedirectStandardError = true)

        let executable =
            match Environment.ProcessPath with
            | path when not (String.IsNullOrWhiteSpace path) -> nonNull path
            | _ -> "dotnet"

        let executableName = Path.GetFileNameWithoutExtension executable

        let probeArguments =
            [ executable
              if String.Equals(executableName, "dotnet", StringComparison.OrdinalIgnoreCase) then
                  Assembly.GetExecutingAssembly().Location
              "--terminal-device-probe" ]

        for argument in [ "-I"; "-c"; script ] @ probeArguments do
            info.ArgumentList.Add argument

        use harness = Process.Start info |> nonNull
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
        let errors = harness.StandardError.ReadToEndAsync(timeout.Token)

        try
            do! harness.WaitForExitAsync timeout.Token
            let! errors = errors
            Expect.equal harness.ExitCode 0 ("PTY probe must succeed.\n" + errors)
        finally
            if not harness.HasExited then
                harness.Kill(true)
    }

let tests =
    testList
        "terminal device.integration"
        [ testCase "wake pipe descriptors are nonblocking and close on exec"
          <| fun () ->
              use pipe = new WakePipe()
              let nonblocking = if OperatingSystem.IsMacOS() then 0x4 else 0x800

              for descriptor in [ pipe.Descriptor; pipe.WriteDescriptor ] do
                  let descriptorFlags = fcntlGet (descriptor, 1) // F_GETFD
                  let statusFlags = fcntlGet (descriptor, 3) // F_GETFL
                  Expect.isGreaterThanOrEqual descriptorFlags 0 "read descriptor flags"
                  Expect.isGreaterThanOrEqual statusFlags 0 "read file status flags"
                  Expect.equal (descriptorFlags &&& 1) 1 "FD_CLOEXEC is set"
                  Expect.equal (statusFlags &&& nonblocking) nonblocking "O_NONBLOCK is set"
          testCaseTask "a real PTY reports size, resizes, reads raw input and restores termios"
          <| verifyPty
          testCaseTask "wake pulses preserve a pending read and input arrives immediately"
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
