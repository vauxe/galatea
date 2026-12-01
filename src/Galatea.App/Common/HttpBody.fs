namespace Galatea.App.Common

open System
open System.IO
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks

// Reads byte-untrusted HTTP bodies under one hard byte budget. Exceeding the budget fails the operation; no caller
// receives a truncated value that could be mistaken for a complete protocol message.
module HttpBody =

    let private validateLimit maxBytes =
        if maxBytes <= 0 then
            invalidArg (nameof maxBytes) "HTTP response limit must be positive"

    let private tooLarge maxBytes =
        InvalidDataException(sprintf "HTTP response exceeds the configured limit of %d bytes" maxBytes)

    let private checkDeclaredLength maxBytes (content: HttpContent) =
        let length = content.Headers.ContentLength

        if length.HasValue && length.Value > int64 maxBytes then
            raise (tooLarge maxBytes)

    let private decode (body: MemoryStream) =
        try
            Utf8.decodeSpan (ReadOnlySpan(body.GetBuffer(), 0, int body.Length))
        with :? DecoderFallbackException as error ->
            raise (InvalidDataException("HTTP response is not valid UTF-8", error))

    let internal withDeadline
        (limit: (TimeSpan * TimeProvider) option)
        (ct: CancellationToken)
        (operation: CancellationToken -> Task<'T>)
        =
        task {
            match limit with
            | None -> return! operation ct
            | Some(timeout, clock) ->
                use elapsed = new CancellationTokenSource(timeout, clock)
                use deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, elapsed.Token)

                try
                    return! operation deadline.Token
                with
                | :? OperationCanceledException when ct.IsCancellationRequested ->
                    return raise (OperationCanceledException ct)
                | :? OperationCanceledException as failure when elapsed.IsCancellationRequested ->
                    return raise (TimeoutException("The HTTP operation exceeded its deadline.", failure))
        }

    type private ReadDeadline(timeout: TimeSpan, clock: TimeProvider, caller: CancellationToken) as this =
        let gate = obj ()
        let lifetime = CancellationTokenSource.CreateLinkedTokenSource caller
        let token = lifetime.Token
        let inactive = Timeout.InfiniteTimeSpan
        let mutable generation = 0L
        let mutable active = ValueNone
        let mutable expired = false
        let mutable cancellation = Task.CompletedTask

        let timer =
            clock.CreateTimer(TimerCallback(fun _ -> this.Expire()), null, inactive, inactive)

        let disarm () =
            if active.IsSome then
                active <- ValueNone
                timer.Change(inactive, inactive) |> ignore

        member private _.Expire() =
            let observed = Volatile.Read(&generation)

            lock gate (fun () ->
                match active with
                | ValueSome(struct (current, started, pending: Task)) when current = observed ->
                    // A callback queued before Change can start after the next read arms the timer.
                    // Treat it as a wakeup and only expire the currently armed read at its own deadline.
                    let remaining = timeout - clock.GetElapsedTime started

                    if not pending.IsCompleted then
                        if remaining <= TimeSpan.Zero then
                            active <- ValueNone
                            expired <- true
                            cancellation <- lifetime.CancelAsync()
                        else
                            timer.Change(max (TimeSpan.FromMilliseconds 1.) remaining, inactive) |> ignore
                | _ -> ())

        member _.Read(stream: Stream, buffer: Memory<byte>) =
            caller.ThrowIfCancellationRequested()

            let read =
                try
                    stream.ReadAsync(buffer, token)
                with :? OperationCanceledException when caller.IsCancellationRequested ->
                    raise (OperationCanceledException caller)

            if read.IsCompletedSuccessfully then
                caller.ThrowIfCancellationRequested()
                read
            else
                let pending = read.AsTask()

                if not pending.IsCompleted then
                    lock gate (fun () ->
                        Interlocked.Increment(&generation) |> ignore
                        active <- ValueSome(struct (generation, clock.GetTimestamp(), pending :> Task))
                        timer.Change(timeout, inactive) |> ignore)

                ValueTask<int>(
                    task {
                        try
                            try
                                let! count = pending
                                caller.ThrowIfCancellationRequested()

                                let timedOut =
                                    lock gate (fun () ->
                                        disarm ()
                                        expired)

                                if timedOut then
                                    return raise (TimeoutException "The HTTP operation exceeded its deadline.")
                                else
                                    return count
                            with
                            | :? OperationCanceledException when caller.IsCancellationRequested ->
                                return raise (OperationCanceledException caller)
                            | :? OperationCanceledException as failure when token.IsCancellationRequested ->
                                return raise (TimeoutException("The HTTP operation exceeded its deadline.", failure))
                        finally
                            lock gate disarm
                    }
                )

        interface IAsyncDisposable with
            member _.DisposeAsync() =
                ValueTask(
                    task {
                        timer.Dispose()
                        let cancelled = lock gate (fun () -> cancellation)

                        try
                            do! cancelled
                        finally
                            lifetime.Dispose()
                    }
                )

    let private withReader timeout (ct: CancellationToken) (stream: Stream) consume =
        match timeout with
        | Some(limit, clock) when limit <> Timeout.InfiniteTimeSpan ->
            task {
                use deadline = new ReadDeadline(limit, clock, ct)
                return! consume (fun buffer -> deadline.Read(stream, buffer))
            }
        | _ -> consume (fun (buffer: Memory<byte>) -> stream.ReadAsync(buffer, ct))

    let internal readUtf8With timeout (maxBytes: int) (content: HttpContent) (ct: CancellationToken) : Task<string> =
        task {
            validateLimit maxBytes
            checkDeclaredLength maxBytes content
            use! stream = withDeadline timeout ct content.ReadAsStreamAsync

            return!
                withReader timeout ct stream (fun read ->
                    BoundedIO.readStreamUsing (int64 maxBytes) (fun () -> tooLarge maxBytes) read decode)
        }

    let readUtf8 maxBytes content ct = readUtf8With None maxBytes content ct

    // A stream may remain open after a terminal event. Stop reading as soon as onData returns false.
    // maxEventChars bounds a pending line plus its event's data. maxBytes bounds the whole stream.
    let private readEvents maxEventChars maxBytes (onData: string -> bool) (read: Memory<byte> -> ValueTask<int>) =
        task {
            let decoder = Utf8.decoder ()
            let bytes = Array.zeroCreate<byte> (min maxBytes 8192)
            let chars = Array.zeroCreate<char> (Utf8.maxCharCount bytes.Length)
            let mutable line = Array.zeroCreate<char> (min maxEventChars 256)
            let mutable lineLength = 0
            let data = StringBuilder()
            let mutable afterCr = false
            let mutable atStart = true
            let mutable total = 0
            let mutable reading = true

            let dispatch () =
                if data.Length > 0 then
                    data.Length <- data.Length - 1 // Remove the newline from the final data field.
                    let payload = data.ToString()
                    data.Clear() |> ignore
                    reading <- onData payload

            let finishLine () =
                if lineLength = 0 then
                    dispatch ()
                else
                    let value = ReadOnlySpan(line, 0, lineLength)
                    lineLength <- 0

                    if value.StartsWith("data:".AsSpan(), StringComparison.Ordinal) then
                        let offset = if value.Length > 5 && value[5] = ' ' then 6 else 5
                        data.Append(value.Slice offset).Append '\n' |> ignore

            let processChar c =
                let bom = atStart && c = '\uFEFF'
                atStart <- false

                if bom then
                    ()
                elif afterCr && c = '\n' then
                    afterCr <- false
                else
                    afterCr <- false

                    match c with
                    | '\r' ->
                        finishLine ()
                        afterCr <- true
                    | '\n' -> finishLine ()
                    | _ ->
                        if lineLength >= maxEventChars - data.Length then
                            raise (
                                InvalidDataException(
                                    sprintf
                                        "HTTP stream event exceeds the configured limit of %d characters"
                                        maxEventChars
                                )
                            )

                        if lineLength = line.Length then
                            let capacity = line.Length + min line.Length (maxEventChars - line.Length)
                            Array.Resize(&line, capacity)

                        line[lineLength] <- c
                        lineLength <- lineLength + 1

            let decodeChunk count flush =
                try
                    let charCount = decoder.GetChars(bytes, 0, count, chars, 0, flush)
                    let mutable index = 0

                    while reading && index < charCount do
                        processChar chars[index]
                        index <- index + 1
                with :? DecoderFallbackException as error ->
                    raise (InvalidDataException("HTTP response is not valid UTF-8", error))

            while reading do
                let! count = read (bytes.AsMemory())

                if count = 0 then
                    decodeChunk 0 true
                    reading <- false
                elif count > maxBytes - total then
                    raise (tooLarge maxBytes)
                else
                    total <- total + count
                    decodeChunk count false
        }

    let internal readSseEventsWith timeout maxEventChars maxBytes (content: HttpContent) onData ct =
        task {
            validateLimit maxBytes
            validateLimit maxEventChars
            checkDeclaredLength maxBytes content
            use! stream = withDeadline timeout ct content.ReadAsStreamAsync
            return! withReader timeout ct stream (readEvents maxEventChars maxBytes onData)
        }

    let readSseEvents maxEventChars maxBytes content onData ct =
        readSseEventsWith None maxEventChars maxBytes content onData ct

    let readSse (maxBytes: int) (content: HttpContent) (onData: string -> bool) (ct: CancellationToken) : Task<unit> =
        readSseEvents maxBytes maxBytes content onData ct
