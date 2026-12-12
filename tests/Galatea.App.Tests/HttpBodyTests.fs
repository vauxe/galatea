module Galatea.App.HttpBodyTests

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.App.Providers
open Galatea.TestSupport

[<NoEquality; NoComparison>]
type internal TimerArm =
    {
        due: TimeSpan
        expire: unit -> bool
        wake: unit -> unit
    }

type internal DeadlineClock() as this =
    inherit TimeProvider()

    let timers = Channel.CreateUnbounded<TimerArm>()
    let mutable ticks = 0L
    let mutable created = 0

    member _.Created = Volatile.Read(&created)

    member _.Advance(duration: TimeSpan) =
        Interlocked.Add(&ticks, duration.Ticks) |> ignore

    member _.Next() =
        timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds 5.)

    override _.TimestampFrequency = TimeSpan.TicksPerSecond
    override _.GetTimestamp() = Volatile.Read(&ticks)

    override _.CreateTimer(callback, state, due, _) =
        Interlocked.Increment(&created) |> ignore
        let gate = obj ()
        let mutable disposed = false
        let mutable disarm = ignore

        let arm due =
            disarm ()

            if due <> Timeout.InfiniteTimeSpan then
                let mutable armed = 1
                let stop () = Interlocked.Exchange(&armed, 0) = 1
                let wake () = callback.Invoke state
                disarm <- fun () -> stop () |> ignore

                let expire () =
                    if stop () then
                        this.Advance due
                        wake ()
                        true
                    else
                        false

                timers.Writer.TryWrite
                    {
                        due = due
                        expire = expire
                        wake = wake
                    }
                |> ignore

        let dispose () =
            lock gate (fun () ->
                disposed <- true
                disarm ())

        arm due

        { new ITimer with
            member _.Change(due, _) =
                lock gate (fun () ->
                    if disposed then
                        false
                    else
                        arm due
                        true)
          interface IDisposable with
              member _.Dispose() = dispose ()
          interface IAsyncDisposable with
              member _.DisposeAsync() =
                  dispose ()
                  ValueTask()
        }

let private chunkStream (read: CancellationToken -> Task<byte array>) =
    { new MemoryStream() with
        override _.ReadAsync(buffer: Memory<byte>, token: CancellationToken) =
            ValueTask<int>(
                task {
                    let! chunk = read token
                    chunk.AsMemory().CopyTo buffer
                    return chunk.Length
                }
            )
    }

let private readChunks eventChars totalBytes (chunks: byte array seq) onData =
    task {
        use chunks = chunks.GetEnumerator()

        use stream =
            chunkStream (fun _ -> Task.FromResult(if chunks.MoveNext() then chunks.Current else [||]))

        use content = new StreamContent(stream)
        do! HttpBody.readSseEventsWith None eventChars totalBytes content onData CancellationToken.None
    }

let private timeout = TimeSpan.FromSeconds 10.
let private wait = TimeSpan.FromSeconds 5.

let tests =
    testList
        "http body/unit"
        [
            testCaseTask "BOM, split UTF-8, mixed newlines and multiple data fields"
            <| fun () ->
                task {
                    let raw =
                        Encoding.UTF8.GetBytes
                            "\uFEFF:keepalive\r\ndata: 界😀\r\ndata:  spaced\r\rdata: tail\n\ndata:last"

                    let events = ResizeArray<string>()

                    do!
                        readChunks 128 raw.Length (Array.map (fun b -> [| b |]) raw) (fun payload ->
                            events.Add payload
                            true)

                    Expect.sequenceEqual
                        events
                        [ "界😀\n spaced"; "tail" ]
                        "only complete events are delivered across read boundaries"
                }

            testCaseTask "event character and total byte limits reject overflow"
            <| fun () ->
                task {
                    let line = Encoding.UTF8.GetBytes "data: 界\n"
                    let endEvent = Encoding.UTF8.GetBytes "\n"
                    let chunks = [ line; endEvent ]
                    let size = line.Length + endEvent.Length
                    let keep _ = true

                    do! readChunks 7 size chunks keep

                    do!
                        throwsTask<InvalidDataException>
                            (fun () -> readChunks 6 size chunks keep)
                            "line character limit"

                    do!
                        throwsTask<InvalidDataException>
                            (fun () -> readChunks 7 (size - 1) chunks keep)
                            "stream byte limit"

                    let multi = [ Encoding.UTF8.GetBytes "data: a\ndata: b\n\n" ]
                    do! readChunks 9 128 multi keep

                    do!
                        throwsTask<InvalidDataException>
                            (fun () -> readChunks 8 128 multi keep)
                            "cumulative event limit"
                }

            testCaseTask "EOF rejects an incomplete UTF-8 sequence"
            <| fun () ->
                throwsTask<InvalidDataException>
                    (fun () ->
                        readChunks 32 32 [ Encoding.UTF8.GetBytes "data: "; [| 0xe7uy; 0x95uy |] ] (fun _ -> true))
                    "flush validates pending UTF-8 bytes"

            testCaseTask "terminal callback disposes the stream without attempting another read"
            <| fun () ->
                task {
                    let mutable reads = 0

                    use stream =
                        chunkStream (fun _ ->
                            reads <- reads + 1
                            Expect.equal reads 1 "one read"
                            Task.FromResult(Encoding.UTF8.GetBytes "data:first\n\ndata:ignored\n\n"))

                    use content = new StreamContent(stream)

                    let onData data =
                        Expect.equal data "first" "only the first payload is delivered"
                        false

                    do! HttpBody.readSseEventsWith None 32 128 content onData CancellationToken.None

                    Expect.isFalse stream.CanRead "reader disposes the stream"
                }

            testCaseTask "a queued wakeup cannot expire the next read and the pending read still times out"
            <| fun () ->
                task {
                    let clock = DeadlineClock()

                    let first =
                        TaskCompletionSource<byte array>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let second =
                        TaskCompletionSource<byte array>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let reads = Queue<Task<byte array>>([ first.Task; second.Task ])

                    use caller = new CancellationTokenSource()
                    use stream = chunkStream (fun token -> reads.Dequeue().WaitAsync token)
                    use content = new StreamContent(stream)

                    let running =
                        HttpBody.readSseEventsWith (Some(timeout, clock)) 32 128 content (fun _ -> true) caller.Token

                    let! _ = clock.Next() // Stream acquisition.
                    let! old = clock.Next()
                    clock.Advance(TimeSpan.FromSeconds 8.)
                    first.SetResult(Encoding.UTF8.GetBytes ":heartbeat\n\n")
                    let! current = clock.Next()

                    Expect.equal current.due timeout "the next read has a full inactivity interval"
                    Expect.isFalse (old.expire ()) "completed read disarmed"
                    clock.Advance(TimeSpan.FromSeconds 2.)
                    old.wake ()
                    let! rearmed = clock.Next()
                    Expect.equal rearmed.due (TimeSpan.FromSeconds 8.) "the next read keeps its deadline"
                    Expect.isFalse running.IsCompleted "old wakeup leaves the current read pending"
                    Expect.equal clock.Created 2 "one acquisition timer and one reusable read timer"
                    Expect.isTrue (rearmed.expire ()) "the current read reaches its deadline"

                    try
                        do! running.WaitAsync wait
                        failtest "Expected the HTTP inactivity deadline to expire"
                    with :? TimeoutException as failure ->
                        Expect.equal failure.Message "The HTTP operation exceeded its deadline." "body read timed out"

                    Expect.isFalse caller.IsCancellationRequested "inactivity leaves the caller token alone"
                }

            testCaseTask "completion at the read deadline either preserves the next read or times out"
            <| fun () ->
                task {
                    for expiryFirst in [ false; true ] do
                        let clock = DeadlineClock()

                        let first =
                            TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let mutable reads = 0

                        use stream =
                            { new MemoryStream() with
                                override _.ReadAsync(buffer: Memory<byte>, token: CancellationToken) =
                                    reads <- reads + 1

                                    if reads = 1 then
                                        buffer.Span[0] <- byte 'x'
                                        ValueTask<int>(first.Task)
                                    else
                                        Expect.isFalse token.IsCancellationRequested "the next read has a live token"
                                        ValueTask<int>(0)
                            }

                        use content = new StreamContent(stream)

                        let running =
                            HttpBody.readUtf8With (Some(timeout, clock)) 128 content CancellationToken.None

                        let! _ = clock.Next() // Stream acquisition.
                        let! read = clock.Next()

                        clock.Advance timeout

                        if expiryFirst then
                            read.wake ()
                            first.SetResult 1

                            try
                                let! _ = running.WaitAsync wait
                                failtest "Expected expiry to win even when the stream returned a chunk"
                            with :? TimeoutException as failure ->
                                Expect.equal failure.Message "The HTTP operation exceeded its deadline." "read timeout"

                            Expect.equal reads 1 "an expired read cannot start another read"
                        else
                            first.SetResult 1
                            read.wake ()

                            let! result = running.WaitAsync wait
                            Expect.equal result "x" "a completed read keeps its chunk"
                            Expect.equal reads 2 "the next read reaches EOF"
                }

            testCaseTask "caller cancellation reports the original token"
            <| fun () ->
                task {
                    let clock = DeadlineClock()
                    use caller = new CancellationTokenSource()
                    let pending = TaskCompletionSource<byte array>()

                    use stream = chunkStream (fun token -> pending.Task.WaitAsync token)
                    use content = new StreamContent(stream)

                    let running =
                        HttpBody.readSseEventsWith (Some(timeout, clock)) 32 128 content (fun _ -> true) caller.Token

                    let! _ = clock.Next()
                    let! read = clock.Next()
                    caller.Cancel()

                    try
                        do! running.WaitAsync wait
                        failtest "Expected caller cancellation"
                    with :? OperationCanceledException as failure ->
                        Expect.equal failure.CancellationToken caller.Token "caller token"

                    Expect.isFalse (read.expire ()) "cancelled read disarmed"
                }
        ]
