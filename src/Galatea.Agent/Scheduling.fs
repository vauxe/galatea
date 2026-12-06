namespace Galatea.Agent

open System
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open System.Threading.Channels

/// An admitted operation can be cancelled by the host while its worker is releasing it.
type internal OperationCancellation(source: CancellationTokenSource) =
    let gate = Lock()
    let token = source.Token
    let mutable releasing = false
    let mutable cancelled = Task.CompletedTask

    let release =
        lazy
            (task {
                let pending =
                    Galatea.Sync.withLock gate (fun () ->
                        releasing <- true
                        cancelled)

                try
                    do! pending
                finally
                    source.Dispose()
            })

    member _.Token = token
    member _.IsCancellationRequested = token.IsCancellationRequested

    member _.Cancel() =
        Galatea.Sync.withLock gate (fun () ->
            if not releasing && not token.IsCancellationRequested then
                // CancelAsync marks the token immediately and invokes registered callbacks asynchronously.
                cancelled <- source.CancelAsync()

            cancelled)

    member _.Run(work: unit -> Task<'value>, ?preserveCancelledResult: 'value -> bool) =
        task {
            let! outcome =
                task {
                    try
                        let! result = work ()
                        return Ok result
                    // boundary: The worker owns the source even when its operation fails.
                    with failure ->
                        return Error failure
                }

            match outcome with
            | Error failure ->
                try
                    do! release.Value
                // boundary: Cancellation callback faults are secondary to a failed worker operation.
                with cleanup ->
                    failure.Data["Cancellation cleanup"] <- cleanup

                ExceptionDispatchInfo.Throw failure
                return Unchecked.defaultof<_>
            | Ok result ->
                try
                    do! release.Value
                with cleanup when
                    token.IsCancellationRequested
                    && (preserveCancelledResult |> Option.exists (fun preserve -> preserve result)) ->
                    Diagnostics.Trace.TraceError("Cancellation cleanup failed: {0}", cleanup)

                return result
        }

/// Both lanes have a single reader. Settlement has its own capacity even at peak admission.
type internal ScheduleOwner() =
    let lane size =
        Channel.CreateBounded<unit -> unit>(BoundedChannelOptions(size, SingleReader = true))

    let requests = lane 128
    let completions = lane 128
    let reader = Lock()

    let drain untilReplied =
        let mutable action = Unchecked.defaultof<unit -> unit>
        let mutable more = true

        while more && not (untilReplied ()) do
            let completed = completions.Reader.TryRead(&action)

            if completed then
                action ()

            let admitted = requests.Reader.TryRead(&action)

            if admitted then
                action ()

            more <- completed || admitted

    let submit (queue: Channel<unit -> unit>) action =
        let mutable reply = ValueNone

        let run () =
            try
                reply <- ValueSome(Ok(action ()))
            // boundary: A failed scheduling command returns its error to the submitting operation.
            with error ->
                reply <- ValueSome(Error error)

        // Register even when full. Reading promotes blocked writers in FIFO order.
        let written = queue.Writer.WriteAsync(run)
        Galatea.Sync.withLock reader (fun () -> drain (fun () -> reply.IsSome))

        // The reader either ran this command or sealed its lane and refused the write.
        if not written.IsCompleted then
            invalidOp "A scheduling write remained pending after draining its lane."

        written.GetAwaiter().GetResult()

        match reply.Value with
        | Ok value -> value
        | Error failure ->
            ExceptionDispatchInfo.Throw failure
            raise failure

    member internal _.AdmissionWriter = requests.Writer

    member _.ReadOrChange(action) = submit requests action

    member _.Settle(action) = submit completions action

    member _.Complete() =
        Galatea.Sync.withLock reader (fun () ->
            requests.Writer.TryComplete() |> ignore
            completions.Writer.TryComplete() |> ignore
            drain (fun () -> false))

[<NoComparison>]
type internal RootCharges =
    {
        active: int
        released: TaskCompletionSource<unit>
    }

/// What happened to a task that a step was waiting for.
type internal TaskSlot =
    | WaitingInline
    | FinishedInline of Outcome
    | Background

/// How a task's result reaches the model. Every task produces exactly one report.
[<RequireQualifiedAccess>]
type internal Report =
    /// The waiting step answers the call with this outcome.
    | Inline of Outcome
    /// The step answers the call with a handle; the outcome follows as a notification.
    | Background
    /// The outcome is delivered as a notification now.
    | Notify of Outcome
    /// Nothing to report: another transition already reported this task.
    | None
