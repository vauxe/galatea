namespace Galatea.Tui

open System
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
        Channel.CreateBounded<unit>(BoundedChannelOptions(1, SingleReader = true))

    let gate = obj ()
    let mutable picker = None
    let mutable reference = None
    let mutable pendingPicker = None
    let mutable pendingReference = None
    let mutable active: (PathWork * CancellationTokenSource) option = None

    let isCurrent =
        function
        | ReadPicker(id, _) -> picker = Some id
        | SearchReferences(id, _, _, _) -> reference = Some id

    let take () =
        lock gate (fun () ->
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
        | SearchReferences(id, directory, query, delayMs) ->
            if delayMs > 0 then
                token.WaitHandle.WaitOne delayMs |> ignore

            token.ThrowIfCancellationRequested()
            ClientEvent.PathsFound(id, LocalPaths.find directory query token)

    let run (work, source: CancellationTokenSource) =
        use source = source

        try
            try
                source.Token.ThrowIfCancellationRequested()
                let result = perform work source.Token

                if not source.IsCancellationRequested then
                    (post result).GetAwaiter().GetResult()
            with :? OperationCanceledException when source.IsCancellationRequested ->
                ()
        finally
            lock gate (fun () -> active <- None)

    let loop () =
        try
            while not cancellation.IsCancellationRequested do
                wake.Reader.ReadAsync(cancellation).AsTask().GetAwaiter().GetResult()
                let mutable work = take ()

                while work.IsSome do
                    run work.Value
                    work <- take ()
        with :? OperationCanceledException when cancellation.IsCancellationRequested ->
            ()

    // Directory enumeration is synchronous. A dedicated worker leaves the UI and
    // cancellation callers runnable even when the thread pool has one worker.
    let worker =
        lazy
            Task.Factory.StartNew(
                Action loop,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            )

    let submit work =
        lock gate (fun () ->
            if isCurrent work then
                match work with
                | ReadPicker _ -> pendingPicker <- Some work
                | SearchReferences _ -> pendingReference <- Some work)

        worker.Force() |> ignore
        wake.Writer.TryWrite() |> ignore

    member _.Reconcile(nextPicker, nextReference) =
        lock gate (fun () ->
            picker <- nextPicker
            reference <- nextReference
            pendingPicker <- pendingPicker |> Option.filter isCurrent
            pendingReference <- pendingReference |> Option.filter isCurrent

            match active with
            | Some(work, source) when not (isCurrent work) -> source.Cancel()
            | _ -> ())

    member _.Read(id, request) = submit (ReadPicker(id, request))

    member _.Search(id, directory, query, delayMs) =
        submit (SearchReferences(id, directory, query, delayMs))

    member _.Completion =
        if worker.IsValueCreated then
            worker.Value
        else
            Task.CompletedTask
