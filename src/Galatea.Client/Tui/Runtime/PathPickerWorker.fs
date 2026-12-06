namespace Galatea.Tui

open System
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks

type private PathWork =
    | ReadPicker of string * PathPickerRead
    | SearchReferences of string * string * string * int

/// Runs one local path operation at a time. Each surface has one replaceable pending request.
type internal PathPickerWorker
    (
        readPicker: PathPickerRead -> CancellationToken -> Result<PathPickerReadResult, string>,
        post: ClientEvent -> Task<unit>,
        cancellation: CancellationToken
    ) =
    let wake =
        Channel.CreateBounded<unit>(
            BoundedChannelOptions(1, SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite)
        )

    let gate = Lock()
    let mutable picker = None
    let mutable reference = None
    let mutable pendingPicker = None
    let mutable pendingReference = None
    let mutable active: (PathWork * CancellationTokenSource) option = None
    let mutable stopping = Task.CompletedTask

    let isCurrent =
        function
        | ReadPicker(id, _) -> picker = Some id
        | SearchReferences(id, _, _, _) -> reference = Some id

    let take () =
        Galatea.Sync.withLock gate (fun () ->
            let work =
                match pendingPicker with
                | Some _ as read ->
                    pendingPicker <- None
                    read
                | None ->
                    let search = pendingReference
                    pendingReference <- None
                    search

            work
            |> Option.map (fun work ->
                let source = CancellationTokenSource.CreateLinkedTokenSource cancellation
                active <- Some(work, source)
                work, source))

    let perform work (token: CancellationToken) =
        match work with
        | ReadPicker(id, request) ->
            let result =
                try
                    readPicker request token
                with
                | :? OperationCanceledException when token.IsCancellationRequested -> reraise ()
                // boundary: A failed filesystem read finishes its picker request and leaves the worker available.
                | error -> Error error.Message

            ClientEvent.PathPickerRead(id, result)
        | SearchReferences(id, directory, query, _) -> ClientEvent.PathsFound(id, LocalPaths.find directory query token)

    let run (work, source: CancellationTokenSource) =
        task {
            use source = source
            let token = source.Token

            let! outcome =
                task {
                    try
                        match work with
                        | SearchReferences(_, _, _, delayMs) when delayMs > 0 -> do! Task.Delay(delayMs, token)
                        | _ -> ()

                        // Enumeration is synchronous and must leave the shared pool free for UI work.
                        let! message =
                            Task.Factory.StartNew(
                                (fun () -> perform work token),
                                token,
                                TaskCreationOptions.LongRunning,
                                TaskScheduler.Default
                            )

                        if not token.IsCancellationRequested then
                            do! post message

                        return Ok()
                    with
                    | :? OperationCanceledException when token.IsCancellationRequested -> return Ok()
                    // boundary: Join cancellation before disposing and rethrowing the worker failure.
                    | error -> return Error(ExceptionDispatchInfo.Capture error)
                }

            let stop =
                Galatea.Sync.withLock gate (fun () ->
                    active <- None
                    let stop = stopping
                    stopping <- Task.CompletedTask
                    stop)

            try
                do! stop
            // boundary: Preserve the primary worker fault if cancellation cleanup also throws.
            with stopError ->
                match outcome with
                | Ok() -> ExceptionDispatchInfo.Throw stopError
                | Error error -> error.SourceException.Data["Cancellation cleanup"] <- stopError

            match outcome with
            | Ok() -> ()
            | Error error -> error.Throw()
        }

    let worker =
        lazy
            (task {
                try
                    while not cancellation.IsCancellationRequested do
                        do! wake.Reader.ReadAsync cancellation
                        let mutable draining = true

                        while draining do
                            match take () with
                            | Some work -> do! run work
                            | None -> draining <- false
                with :? OperationCanceledException when cancellation.IsCancellationRequested ->
                    ()
            }
            :> Task)

    let submit work =
        let queued =
            Galatea.Sync.withLock gate (fun () ->
                if isCurrent work then
                    match work with
                    | ReadPicker _ -> pendingPicker <- Some work
                    | SearchReferences _ -> pendingReference <- Some work

                    true
                else
                    false)

        if queued then
            worker.Force() |> ignore
            wake.Writer.TryWrite() |> ignore

    member _.Reconcile(nextPicker, nextReference) =
        Galatea.Sync.withLock gate (fun () ->
            picker <- nextPicker
            reference <- nextReference
            pendingPicker <- pendingPicker |> Option.filter isCurrent
            pendingReference <- pendingReference |> Option.filter isCurrent

            match active with
            | Some(work, source) when not (isCurrent work) && not source.IsCancellationRequested ->
                stopping <- source.CancelAsync()
            | _ -> ())

    member _.Read(id, request) = submit (ReadPicker(id, request))

    member _.Search(id, directory, query, delayMs) =
        submit (SearchReferences(id, directory, query, delayMs))

    member _.Completion =
        if worker.IsValueCreated then
            worker.Value
        else
            Task.CompletedTask
