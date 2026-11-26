namespace Galatea.Terminal

open System
open System.Threading.Channels
open System.Threading
open System.Threading.Tasks

[<Flags>]
type internal UiSignal =
    | None = 0
    | Invalidate = 1
    | Resize = 2
    | OutputReady = 4
    | Attention = 8

type internal UiMessage =
    | Input of InputEvent list
    | Run of (unit -> unit)
    | Finish

/// Capacity stays reserved until dispatch finishes, including startup buffering.
type internal UiDelivery(message: UiMessage, release: unit -> unit) =
    let mutable released = 0
    member _.Message = message

    interface IDisposable with
        member _.Dispose() =
            if Interlocked.Exchange(&released, 1) = 0 then
                release ()

/// Ordered work with bounded admission; control notifications never enter this queue.
type internal UiMailbox(?inputBatches: int, ?inputBytes: int, ?postedActions: int) =
    let batchLimit = defaultArg inputBatches 32
    let byteLimit = defaultArg inputBytes (1024 * 1024)
    let actionLimit = defaultArg postedActions 256
    let gate = obj ()
    let mutable batches = 0
    let mutable bytes = 0L
    let mutable actions = 0
    let mutable signals = UiSignal.None
    let mutable closed = false
    let mutable attention: string option = None

    let completion () =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable available = completion ()
    let mutable space = completion ()

    do
        if batchLimit < 1 || byteLimit < 1 || actionLimit < 1 then
            invalidArg "capacity" "Mailbox capacities must be positive."

    let queue = Channel.CreateBounded<UiDelivery>(batchLimit + actionLimit)

    let wake () =
        available.TrySetResult() |> ignore
        available <- completion ()

    let wakeSpace () =
        space.TrySetResult() |> ignore
        space <- completion ()

    // Cancellation wakes an asynchronous signal. Inline UI cleanup could join
    // a reader whose cancellation callback has not run on this source yet.
    let waitForChange (pending: Task) (cancellation: CancellationToken) pulse =
        task {
            use _registration = cancellation.Register(fun () -> lock gate pulse)
            do! pending
            cancellation.ThrowIfCancellationRequested()
        }

    let release input weight =
        lock gate (fun () ->
            if input then
                batches <- batches - 1
                bytes <- bytes - weight
            else
                actions <- actions - 1

            wakeSpace ())

    let enqueue message input weight =
        if input then
            batches <- batches + 1
            bytes <- bytes + weight
        else
            actions <- actions + 1

        if not (queue.Writer.TryWrite(new UiDelivery(message, fun () -> release input weight))) then
            invalidOp "Mailbox accounting exceeded its channel capacity."

        wake ()

    let weight events =
        events
        |> List.sumBy (fun event ->
            let length =
                match event with
                | TextInput text
                | Paste text
                | Reply(DeviceAttributes text)
                | Reply(TerminalName text) -> text.Length
                | KeyInput press ->
                    match press.Key with
                    | Key.Character text -> text.Length
                    | _ -> 0
                | _ -> 0

            64L + 2L * int64 length)

    /// A single large paste may occupy the input budget exclusively. The decoder
    /// limits paste to 16 MiB; 33 MiB covers UTF-16 text and its final read batch.
    let sendInput (events: InputEvent list option) (cancellation: CancellationToken) =
        let message, size =
            match events with
            | Some events -> Input events, weight events
            | None -> Finish, 0L

        if size > 33L * 1024L * 1024L then
            invalidArg "events" "Decoded input batch exceeds its maximum size."

        task {
            let mutable admitted = false

            while not admitted do
                cancellation.ThrowIfCancellationRequested()

                let wait =
                    lock gate (fun () ->
                        ObjectDisposedException.ThrowIf(closed, "UiMailbox")

                        if batches < batchLimit && (batches = 0 || bytes + size <= int64 byteLimit) then
                            enqueue message true size
                            admitted <- true
                            Task.CompletedTask
                        else
                            space.Task :> Task)

                if not admitted then
                    do! waitForChange wait cancellation wakeSpace
        }

    member _.SendInputAsync(events, cancellation) = sendInput (Some events) cancellation
    member _.FinishInputAsync(cancellation) = sendInput None cancellation

    member _.TryPost(action) =
        lock gate (fun () ->
            if closed || actions >= actionLimit then
                false
            else
                enqueue (Run action) false 0L
                true)

    /// External producers await space; the loop continues processing input and frames.
    member _.PostAsync(action, cancellation: CancellationToken) =
        task {
            let mutable result = None

            while result.IsNone do
                cancellation.ThrowIfCancellationRequested()

                let pending =
                    lock gate (fun () ->
                        if closed then
                            result <- Some false
                            Task.CompletedTask
                        elif actions < actionLimit then
                            enqueue (Run action) false 0L
                            result <- Some true
                            Task.CompletedTask
                        else
                            space.Task :> Task)

                if result.IsNone then
                    do! waitForChange pending cancellation wakeSpace

            return result.Value
        }

    member _.Signal(signal) =
        lock gate (fun () ->
            if not closed then
                let combined = signals ||| signal

                if combined <> signals then
                    signals <- combined
                    wake ())

    member _.NotifyAttention(control) =
        lock gate (fun () ->
            if not closed then
                attention <- Some control

                if signals &&& UiSignal.Attention = UiSignal.None then
                    signals <- signals ||| UiSignal.Attention
                    wake ())

    member _.HasAttention = lock gate (fun () -> attention.IsSome)

    member _.TakeAttention() =
        lock gate (fun () ->
            let current = attention
            attention <- None
            current)

    member _.TakeSignals() =
        lock gate (fun () ->
            let result = signals
            signals <- UiSignal.None
            result)

    member _.TryTake() =
        lock gate (fun () ->
            let mutable delivery = Unchecked.defaultof<UiDelivery>

            if queue.Reader.TryRead(&delivery) then
                Some delivery
            else
                None)

    member _.DrainTo(buffer: Collections.Generic.Queue<UiDelivery>) =
        lock gate (fun () ->
            let mutable delivery = Unchecked.defaultof<UiDelivery>

            while queue.Reader.TryRead(&delivery) do
                buffer.Enqueue delivery)

    member _.WaitAsync(cancellation: CancellationToken) =
        let pending =
            lock gate (fun () ->
                ObjectDisposedException.ThrowIf(closed, "UiMailbox")

                if queue.Reader.Count > 0 || signals <> UiSignal.None then
                    Task.CompletedTask
                else
                    available.Task :> Task)

        waitForChange pending cancellation wake :> Task

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                closed <- true

                queue.Writer.TryComplete() |> ignore
                let mutable delivery = Unchecked.defaultof<UiDelivery>

                while queue.Reader.TryRead(&delivery) do
                    (delivery :> IDisposable).Dispose()

                space.TrySetResult() |> ignore
                wake ())
