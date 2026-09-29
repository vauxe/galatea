module Galatea.App.ClientHostTests

open System
open System.IO
open System.Reflection
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

/// A real Connection codec over a peer whose write side never drains.
type private BlockedPeer() =
    inherit Stream()
    let incoming = Channel.CreateUnbounded<byte array>()

    let writing =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let cancelled =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let releaseWrites =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let requests = Channel.CreateUnbounded<Request>()
    let outgoing = StringBuilder()

    let mutable pending = Array.empty<byte>
    let mutable offset = 0
    let mutable closed = false

    member _.Writing = writing.Task
    member _.Cancelled = cancelled.Task
    member _.Requests = requests.Reader
    member _.ReleaseWrites() = releaseWrites.TrySetResult() |> ignore

    member _.Disconnect() =
        incoming.Writer.TryWrite Array.empty |> ignore

    member _.Notify notification =
        incoming.Writer.TryWrite(Encoding.UTF8.GetBytes(Protocol.encode notification + "\n"))
        |> ignore

    override _.CanRead = true
    override _.CanWrite = true
    override _.CanSeek = false
    override _.Length = raise (NotSupportedException())

    override _.Position
        with get () = raise (NotSupportedException())
        and set _ = raise (NotSupportedException())

    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength _ = raise (NotSupportedException())
    override _.Flush() = ()
    override _.Read(_, _, _) = raise (NotSupportedException())

    override _.Write(_, _, _) =
        if closed then
            raise (ObjectDisposedException "peer")
        else
            raise (NotSupportedException())

    override this.Dispose(disposing) =
        closed <- true
        base.Dispose(disposing)

    override _.ReadAsync(destination: Memory<byte>, cancellation) =
        ValueTask<int>(
            task {
                if offset = pending.Length then
                    let! bytes = incoming.Reader.ReadAsync(cancellation).AsTask()
                    pending <- bytes
                    offset <- 0

                let count = min destination.Length (pending.Length - offset)
                pending.AsMemory(offset, count).CopyTo destination
                offset <- offset + count
                return count
            }
        )

    override _.WriteAsync(source: ReadOnlyMemory<byte>, cancellation) =
        ValueTask(
            task {
                writing.TrySetResult() |> ignore

                try
                    do! releaseWrites.Task.WaitAsync cancellation
                    outgoing.Append(Encoding.UTF8.GetString(source.ToArray())) |> ignore

                    let mutable lineEnd = outgoing.ToString().IndexOf('\n')

                    while lineEnd >= 0 do
                        let line = outgoing.ToString(0, lineEnd).TrimEnd('\r')
                        outgoing.Remove(0, lineEnd + 1) |> ignore

                        match Galatea.Protocol.Protocol.decode 1_048_576 line with
                        | Ok request -> requests.Writer.TryWrite request |> ignore
                        | Error problem -> failwith problem.text

                        lineEnd <- outgoing.ToString().IndexOf('\n')
                finally
                    cancelled.TrySetResult() |> ignore
            }
        )

let tests =
    testList
        "client host"
        [ testList
              "integration"
              [ testCase "explicit right-click copy clears selection only after clipboard success"
                <| fun () ->
                    use peer = new BlockedPeer()
                    use writer = new StreamWriter(peer, UTF8Encoding(false), 1024, true)

                    let constructor =
                        typeof<Connection>.GetConstructors(BindingFlags.Instance ||| BindingFlags.NonPublic)
                        |> Array.find (fun candidate -> candidate.GetParameters().Length = 2)

                    let connection = constructor.Invoke [| peer; writer |] :?> Connection
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                    let terminal = TestPresentation()
                    let copies = System.Collections.Concurrent.ConcurrentQueue<string>()

                    let copyText text =
                        copies.Enqueue text

                        if copies.Count = 2 then
                            Error "Test clipboard failure."
                        else
                            Ok()

                    let running =
                        TerminalClient.runWith
                            terminal.Device
                            terminal.Attach
                            copyText
                            "/tmp"
                            "main"
                            connection
                            lifetime.Token

                    let waitUntil description condition =
                        while not (condition ()) do
                            if lifetime.IsCancellationRequested then
                                failtestf "Timed out waiting for %s. Screen: %s" description terminal.Screen

                            Task.Delay(20, lifetime.Token).GetAwaiter().GetResult()

                    let selectedCell x y =
                        terminal.Cell(x, y)
                        |> Option.exists (fun cell -> cell.Attributes.HasFlag TextAttributes.Reverse)

                    let findText () =
                        terminal.Screen.Split('\n')
                        |> Array.mapi (fun y row -> row.IndexOf("alpha", StringComparison.Ordinal), y)
                        |> Array.tryFind (fun (x, _) -> x >= 0)
                        |> Option.defaultWith (fun () -> failtestf "Expected message on screen: %s" terminal.Screen)

                    let rightClick () =
                        let x, y = findText ()
                        terminal.Push(sprintf "\u001b[<2;%d;%dM" (x + 2) (y + 1))

                    try
                        peer.ReleaseWrites()
                        peer.Notify(Notification.Delta("main", "turn", "attempt", false, "alpha beta"))
                        terminal.WaitFor("alpha beta", lifetime.Token).GetAwaiter().GetResult()
                        let x, y = findText ()
                        terminal.Push(sprintf "\u001b[<0;%d;%dM" (x + 1) (y + 1))
                        terminal.Push(sprintf "\u001b[<32;%d;%dM" (x + 6) (y + 1))
                        waitUntil "selected message" (fun () -> selectedCell (x + 2) y)
                        terminal.Push(sprintf "\u001b[<0;%d;%dm" (x + 6) (y + 1))
                        terminal.WaitFor("Copied.", lifetime.Token).GetAwaiter().GetResult()
                        Expect.equal (copies.ToArray()) [| "alpha " |] "release automatically copies once"
                        let x, y = findText ()
                        Expect.isTrue (selectedCell (x + 2) y) "automatic copy success retains the selection"

                        rightClick ()
                        terminal.WaitFor("Test clipboard failure.", lifetime.Token).GetAwaiter().GetResult()
                        Expect.equal copies.Count 2 "the first right click attempted explicit copy"
                        let x, y = findText ()
                        Expect.isTrue (selectedCell (x + 2) y) "failed explicit copy retains the selection"

                        rightClick ()
                        waitUntil "successful explicit copy" (fun () -> copies.Count = 3)

                        waitUntil "confirmed selection clearing" (fun () ->
                            let x, y = findText ()
                            not (selectedCell (x + 2) y))

                        Expect.equal
                            (copies.ToArray())
                            [| "alpha "; "alpha "; "alpha " |]
                            "each copy uses the same range"

                        rightClick ()
                        terminal.WaitFor("Copy message", lifetime.Token).GetAwaiter().GetResult()
                        Expect.equal copies.Count 3 "a later right click opens message actions"
                    finally
                        lifetime.Cancel()

                        try
                            running.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                        with :? OperationCanceledException ->
                            ()

                        connection.Close().GetAwaiter().GetResult()

                testCase "blocked protocol write does not block typing, received notices or shutdown"
                <| fun () ->
                    use peer = new BlockedPeer()
                    use writer = new StreamWriter(peer, UTF8Encoding(false), 1024, true)

                    let constructor =
                        typeof<Connection>.GetConstructors(BindingFlags.Instance ||| BindingFlags.NonPublic)
                        |> Array.find (fun candidate -> candidate.GetParameters().Length = 2)

                    let connection = constructor.Invoke [| peer; writer |] :?> Connection
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let terminal = TestPresentation()

                    let running =
                        TerminalClient.runWith
                            terminal.Device
                            terminal.Attach
                            (fun _ -> Ok())
                            "/tmp"
                            "main"
                            connection
                            lifetime.Token

                    try
                        peer.Writing.WaitAsync(lifetime.Token).GetAwaiter().GetResult()
                        terminal.WaitFor("Describe what you want to do", lifetime.Token).GetAwaiter().GetResult()
                        terminal.Push "draft while blocked"
                        terminal.WaitFor("draft while blocked", lifetime.Token).GetAwaiter().GetResult()

                        peer.Notify(
                            Notification.Problem
                                { id = None
                                  text = "notice while blocked" }
                        )

                        terminal.WaitFor("notice while blocked", lifetime.Token).GetAwaiter().GetResult()

                        Expect.isFalse
                            peer.Cancelled.IsCompleted
                            "write is still blocked while input and notifications advance"
                    finally
                        lifetime.Cancel()

                        try
                            running.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                        with :? OperationCanceledException ->
                            ()

                        peer.Cancelled.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                        connection.Close().GetAwaiter().GetResult()

                testCase "quit waits for blocked message write and admission before exiting"
                <| fun () ->
                    use peer = new BlockedPeer()
                    use writer = new StreamWriter(peer, UTF8Encoding(false), 1024, true)

                    let constructor =
                        typeof<Connection>.GetConstructors(BindingFlags.Instance ||| BindingFlags.NonPublic)
                        |> Array.find (fun candidate -> candidate.GetParameters().Length = 2)

                    let connection = constructor.Invoke [| peer; writer |] :?> Connection
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                    let terminal = TestPresentation()

                    let running =
                        TerminalClient.runWith
                            terminal.Device
                            terminal.Attach
                            (fun _ -> Ok())
                            "/tmp"
                            "main"
                            connection
                            lifetime.Token

                    try
                        peer.Writing.WaitAsync(lifetime.Token).GetAwaiter().GetResult()
                        terminal.WaitFor("Describe what you want to do", lifetime.Token).GetAwaiter().GetResult()
                        terminal.WaitForFocusedRegion("composer", lifetime.Token).GetAwaiter().GetResult()
                        terminal.Push "message while blocked"
                        terminal.WaitFor("message while blocked", lifetime.Token).GetAwaiter().GetResult()
                        terminal.Push "\r"

                        let draftCleared = DateTime.UtcNow.AddSeconds 5.

                        while (terminal.FocusedEditor |> Option.map fst) <> Some "" do
                            if DateTime.UtcNow >= draftCleared then
                                failtestf "Expected submitted draft to clear; focused editor=%A" terminal.FocusedEditor

                            Task.Delay(20, lifetime.Token).GetAwaiter().GetResult()

                        terminal.Push "/quit"
                        terminal.Push "\r"

                        terminal
                            .WaitFor("Waiting for pending message admission before exit.", lifetime.Token)
                            .GetAwaiter()
                            .GetResult()

                        Expect.isFalse running.IsCompleted "quit waits while the message write is blocked"
                        peer.ReleaseWrites()

                        let mutable submitted = None

                        while submitted.IsNone do
                            let request =
                                peer.Requests.ReadAsync(lifetime.Token).AsTask().GetAwaiter().GetResult()

                            match request with
                            | Request.Message message -> submitted <- Some message
                            | _ -> ()

                        let message = submitted.Value
                        Expect.equal message.text "message while blocked" "the queued message was written"
                        Expect.isFalse running.IsCompleted "writing alone does not confirm admission"
                        peer.Notify(Notification.Accepted(message.id, "session", "input", 1L))
                        running.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
                    finally
                        lifetime.Cancel()

                        try
                            running.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                        with :? OperationCanceledException ->
                            ()

                        connection.Close().GetAwaiter().GetResult()

                testCase "keyboard exit keeps disconnected recovery drafts until explicit quit"
                <| fun () ->
                    use peer = new BlockedPeer()
                    use writer = new StreamWriter(peer, UTF8Encoding(false), 1024, true)

                    let constructor =
                        typeof<Connection>.GetConstructors(BindingFlags.Instance ||| BindingFlags.NonPublic)
                        |> Array.find (fun candidate -> candidate.GetParameters().Length = 2)

                    let connection = constructor.Invoke [| peer; writer |] :?> Connection
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                    let terminal = TestPresentation()

                    let running =
                        TerminalClient.runWith
                            terminal.Device
                            terminal.Attach
                            (fun _ -> Ok())
                            "/tmp"
                            "main"
                            connection
                            lifetime.Token

                    try
                        peer.ReleaseWrites()
                        terminal.WaitForFocusedRegion("composer", lifetime.Token).GetAwaiter().GetResult()
                        terminal.Push "unconfirmed message"
                        terminal.Push "\r"
                        let mutable sent = false

                        while not sent do
                            match peer.Requests.ReadAsync(lifetime.Token).AsTask().GetAwaiter().GetResult() with
                            | Request.Message _ -> sent <- true
                            | _ -> ()

                        terminal.Push "newer draft"
                        terminal.WaitFor("newer draft", lifetime.Token).GetAwaiter().GetResult()
                        peer.Disconnect()
                        terminal.WaitFor("Disconnected", lifetime.Token).GetAwaiter().GetResult()
                        terminal.Push "\u0015/warnings\r"
                        terminal.WaitFor("Restore recovered message", lifetime.Token).GetAwaiter().GetResult()
                        terminal.Push "\u001b"
                        terminal.WaitForFocusedRegion("composer", lifetime.Token).GetAwaiter().GetResult()
                        terminal.Push "\u0004"
                        terminal.WaitFor("Recovered drafts remain", lifetime.Token).GetAwaiter().GetResult()
                        Expect.isFalse running.IsCompleted "empty Ctrl+D keeps the recovered message"
                        terminal.Push "\u001b"
                        terminal.WaitForFocusedRegion("composer", lifetime.Token).GetAwaiter().GetResult()
                        terminal.Push "\u0003"
                        terminal.WaitFor("Recovered drafts remain", lifetime.Token).GetAwaiter().GetResult()
                        Expect.isFalse running.IsCompleted "empty Ctrl+C also keeps the recovered message"
                        terminal.Push "\u001b"
                        terminal.WaitForFocusedRegion("composer", lifetime.Token).GetAwaiter().GetResult()
                        terminal.Push "/quit\r"
                        running.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
                    finally
                        lifetime.Cancel()

                        try
                            running.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                        with :? OperationCanceledException ->
                            ()

                        connection.Close().GetAwaiter().GetResult() ] ]
