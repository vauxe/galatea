module Galatea.App.ClientHostTests

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

/// A client whose send operation can be held while input and notifications continue.
type private BlockedPeer() =
    let peer = new ClientConnectionFixture()

    let writing =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let cancelled =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let releaseWrites =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    member _.Writing = writing.Task
    member _.Cancelled = cancelled.Task
    member _.ReadRequest cancellation = peer.ReadRequest cancellation
    member _.ReleaseWrites() = releaseWrites.TrySetResult() |> ignore
    member _.Disconnect() = peer.Disconnect()

    member _.Notify notification =
        task { return! peer.Notify(notification, CancellationToken.None) }

    interface IClientConnection with
        member _.Read cancellation = peer.Connection.Read cancellation
        member _.Reconnect cancellation = peer.Connection.Reconnect cancellation
        member _.Close() = peer.Connection.Close()

        member _.Send(request, cancellation) =
            task {
                writing.TrySetResult() |> ignore

                try
                    do! releaseWrites.Task.WaitAsync cancellation
                    return! peer.Connection.Send(request, cancellation)
                finally
                    cancelled.TrySetResult() |> ignore
            }

    interface IDisposable with
        member _.Dispose() = (peer :> IDisposable).Dispose()

let tests =
    testList
        "client host"
        [
            testList
                "integration"
                [
                    testCaseTask "explicit reader copy clears selection only after clipboard success"
                    <| fun () ->
                        task {
                            use peer = new BlockedPeer()
                            let connection = peer :> IClientConnection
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
                                TestTerminalClient.runWith
                                    terminal.Device
                                    terminal.Attachments
                                    copyText
                                    "/tmp"
                                    "main"
                                    connection
                                    lifetime.Token

                            let waitUntil description condition =
                                task {
                                    while not (condition ()) do
                                        if lifetime.IsCancellationRequested then
                                            failtestf "Timed out waiting for %s. Screen: %s" description terminal.Screen

                                        do! Task.Delay(20, lifetime.Token)

                                    return ()
                                }

                            let selectedCell (frame: TestFrame) x y =
                                frame.Cell(x, y)
                                |> Option.exists (fun cell ->
                                    cell.Attributes.HasFlag TextAttributes.Reverse
                                    || (cell.Background.HasValue
                                        && (frame.Cell(0, y)
                                            |> Option.forall (fun margin -> cell.Background <> margin.Background))))

                            let selectedText () =
                                terminal.Frame
                                |> Option.bind (fun frame ->
                                    frame.FindText "alpha"
                                    |> Option.map (fun (x, y) -> selectedCell frame (x + 2) y))

                            let copySelection () =
                                terminal.ClickControl("conversation:copy-selection", lifetime.Token)

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            peer.ReleaseWrites()

                                            do!
                                                peer.Notify(
                                                    ServerFrame.Event(
                                                        HostEvent.Delta("main", Some "turn", false, "alpha beta")
                                                    )
                                                )

                                            let! x, y =
                                                terminal.WaitForFrame(
                                                    "streaming text for selection",
                                                    _.FindText("alpha beta"),
                                                    lifetime.Token
                                                )

                                            terminal.Push(sprintf "\u001b[<0;%d;%dM" (x + 1) (y + 1))
                                            terminal.Push(sprintf "\u001b[<32;%d;%dM" (x + 6) (y + 1))
                                            do! waitUntil "selected message" (fun () -> selectedText () = Some true)
                                            terminal.Push(sprintf "\u001b[<0;%d;%dm" (x + 6) (y + 1))
                                            do! terminal.WaitFor("Copied.", lifetime.Token)

                                            Expect.equal
                                                (copies.ToArray())
                                                [| "alpha " |]
                                                "release automatically copies once"


                                            Expect.equal
                                                (selectedText ())
                                                (Some true)
                                                "automatic copy success retains the selection"

                                            do! copySelection ()
                                            do! terminal.WaitFor("Test clipboard failure.", lifetime.Token)
                                            Expect.equal copies.Count 2 "the first explicit copy reaches the clipboard"

                                            Expect.equal
                                                (selectedText ())
                                                (Some true)
                                                "failed explicit copy retains the selection"

                                            do! copySelection ()

                                            do! waitUntil "successful explicit copy" (fun () -> copies.Count = 3)


                                            do!
                                                waitUntil "confirmed selection clearing" (fun () ->
                                                    selectedText () = Some false)


                                            Expect.equal
                                                (copies.ToArray())
                                                [| "alpha "; "alpha "; "alpha " |]
                                                "each copy uses the same range"

                                            do! terminal.WaitForNoBounds("conversation:copy-selection", lifetime.Token)
                                            Expect.equal copies.Count 3 "the affordance disappears with the selection"

                                        })
                                    (fun () ->
                                        task {
                                            lifetime.Cancel()

                                            try
                                                do! running.WaitAsync(TimeSpan.FromSeconds 3.)
                                            with :? OperationCanceledException ->
                                                ()

                                            return! connection.Close()
                                        }))
                        }

                    testCaseTask "blocked protocol write does not block typing, received notices or shutdown"
                    <| fun () ->
                        task {
                            use peer = new BlockedPeer()
                            let connection = peer :> IClientConnection
                            use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let terminal = TestPresentation()

                            let running =
                                TestTerminalClient.runWith
                                    terminal.Device
                                    terminal.Attachments
                                    (fun _ -> Ok())
                                    "/tmp"
                                    "main"
                                    connection
                                    lifetime.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! peer.Writing.WaitAsync(lifetime.Token)
                                            do! terminal.WaitFor("❯ ", lifetime.Token)
                                            terminal.Push "draft while blocked"
                                            do! terminal.WaitFor("draft while blocked", lifetime.Token)

                                            do!
                                                peer.Notify(
                                                    ServerFrame.Problem
                                                        {
                                                            owner = ProblemOwner.Host
                                                            code = ProblemCode.Refused
                                                            text = "notice while blocked"
                                                        }
                                                )

                                            do! terminal.WaitFor("notice while blocked", lifetime.Token)

                                            return
                                                Expect.isFalse
                                                    peer.Cancelled.IsCompleted
                                                    "write is still blocked while input and notifications advance"
                                        })
                                    (fun () ->
                                        task {
                                            lifetime.Cancel()

                                            try
                                                do! running.WaitAsync(TimeSpan.FromSeconds 3.)
                                            with :? OperationCanceledException ->
                                                ()

                                            do! peer.Cancelled.WaitAsync(TimeSpan.FromSeconds 3.)
                                            return! connection.Close()
                                        }))
                        }

                    testCaseTask "quit waits for blocked message write and admission before exiting"
                    <| fun () ->
                        task {
                            use peer = new BlockedPeer()
                            let connection = peer :> IClientConnection
                            use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                            let terminal = TestPresentation()

                            let running =
                                TestTerminalClient.runWith
                                    terminal.Device
                                    terminal.Attachments
                                    (fun _ -> Ok())
                                    "/tmp"
                                    "main"
                                    connection
                                    lifetime.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! peer.Writing.WaitAsync(lifetime.Token)
                                            do! terminal.WaitFor("❯ ", lifetime.Token)
                                            do! terminal.WaitForFocusedRegion("composer", lifetime.Token)
                                            terminal.Push "message while blocked"
                                            do! terminal.WaitFor("message while blocked", lifetime.Token)
                                            terminal.Push "\r"
                                            let timer = Stopwatch.StartNew()

                                            while (terminal.FocusedEditor |> Option.map fst) <> Some "" do
                                                if timer.Elapsed >= TimeSpan.FromSeconds 5. then
                                                    failtestf
                                                        "Expected submitted draft to clear; focused editor=%O"
                                                        terminal.FocusedEditor

                                                do! Task.Delay(20, lifetime.Token)

                                            terminal.Push "\u0010quit\r"

                                            do!
                                                terminal.WaitFor(
                                                    "Waiting for message confirmation before closing.",
                                                    lifetime.Token
                                                )


                                            Expect.isFalse
                                                running.IsCompleted
                                                "quit waits while the message write is blocked"

                                            peer.ReleaseWrites()
                                            let mutable submitted = None

                                            while submitted.IsNone do
                                                let! request = peer.ReadRequest(lifetime.Token)

                                                match request with
                                                | Request.Message message -> submitted <- Some message
                                                | _ -> ()

                                            let message = submitted.Value

                                            Expect.equal
                                                message.text
                                                "message while blocked"
                                                "the queued message was written"

                                            Expect.isFalse
                                                running.IsCompleted
                                                "writing alone does not confirm admission"

                                            do!
                                                peer.Notify(
                                                    ServerFrame.Reply(
                                                        message.id,
                                                        HostReply.Accepted(
                                                            AdmissionKind.Message,
                                                            (match message.target with
                                                             | MessageTarget.Selector(s, _) ->
                                                                 SessionTarget.ofSelector s
                                                             | MessageTarget.Session s -> s),
                                                            "input",
                                                            1L
                                                        )
                                                    )
                                                )

                                            return! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                        })
                                    (fun () ->
                                        task {
                                            lifetime.Cancel()

                                            try
                                                do! running.WaitAsync(TimeSpan.FromSeconds 3.)
                                            with :? OperationCanceledException ->
                                                ()

                                            return! connection.Close()
                                        }))
                        }

                    testCaseTask "keyboard exit keeps disconnected recovery drafts until explicit quit"
                    <| fun () ->
                        task {
                            use peer = new BlockedPeer()
                            let connection = peer :> IClientConnection
                            use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                            let terminal = TestPresentation()

                            let running =
                                TestTerminalClient.runWith
                                    terminal.Device
                                    terminal.Attachments
                                    (fun _ -> Ok())
                                    "/tmp"
                                    "main"
                                    connection
                                    lifetime.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            peer.ReleaseWrites()
                                            do! terminal.WaitForFocusedRegion("composer", lifetime.Token)
                                            terminal.Push "unconfirmed message"
                                            terminal.Push "\r"
                                            let mutable sent = false

                                            while not sent do
                                                let! awaited33 = peer.ReadRequest(lifetime.Token)

                                                match awaited33 with
                                                | Request.Message _ -> sent <- true
                                                | _ -> ()

                                            terminal.Push "newer draft"
                                            do! terminal.WaitFor("newer draft", lifetime.Token)
                                            peer.Disconnect()
                                            do! terminal.WaitFor("Offline", lifetime.Token)
                                            terminal.Push "\u0015\u0010warnings\r"
                                            do! terminal.WaitFor("Restore to empty composer", lifetime.Token)
                                            terminal.Push "\u001b"
                                            do! terminal.WaitForFocusedRegion("composer", lifetime.Token)
                                            terminal.Push "\u0004"
                                            do! terminal.WaitFor("Recovered drafts remain", lifetime.Token)

                                            Expect.isFalse
                                                running.IsCompleted
                                                "empty Ctrl+D keeps the recovered message"

                                            terminal.Push "\u001b"
                                            do! terminal.WaitForFocusedRegion("composer", lifetime.Token)
                                            terminal.Push "\u0003"
                                            do! terminal.WaitFor("Recovered drafts remain", lifetime.Token)

                                            Expect.isFalse
                                                running.IsCompleted
                                                "empty Ctrl+C also keeps the recovered message"

                                            terminal.Push "\u001b"
                                            do! terminal.WaitForFocusedRegion("composer", lifetime.Token)
                                            terminal.Push "\u0010quit\r"
                                            return! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                        })
                                    (fun () ->
                                        task {
                                            lifetime.Cancel()

                                            try
                                                do! running.WaitAsync(TimeSpan.FromSeconds 3.)
                                            with :? OperationCanceledException ->
                                                ()

                                            return! connection.Close()
                                        }))
                        }
                ]
        ]
