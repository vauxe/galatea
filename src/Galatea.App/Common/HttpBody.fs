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
                with :? OperationCanceledException as failure when
                    elapsed.IsCancellationRequested && not ct.IsCancellationRequested ->
                    return raise (TimeoutException("The HTTP operation exceeded its deadline.", failure))
        }

    let private readChunk timeout ct (stream: Stream) (buffer: Memory<byte>) =
        match timeout with
        | None -> stream.ReadAsync(buffer, ct)
        | Some _ -> ValueTask<int>(withDeadline timeout ct (fun token -> stream.ReadAsync(buffer, token).AsTask()))

    let internal readUtf8With timeout (maxBytes: int) (content: HttpContent) (ct: CancellationToken) : Task<string> =
        task {
            validateLimit maxBytes
            checkDeclaredLength maxBytes content
            use! stream = withDeadline timeout ct content.ReadAsStreamAsync

            return!
                BoundedIO.readStreamUsing
                    (int64 maxBytes)
                    (fun () -> tooLarge maxBytes)
                    (readChunk timeout ct stream)
                    decode
        }

    let readUtf8 maxBytes content ct = readUtf8With None maxBytes content ct

    // Incremental SSE parsing is necessary because a valid stream may remain open after one event. `onData` returns
    // false once the caller has its terminal protocol message; the response stream is then disposed immediately.
    // `maxEventChars` bounds one pending line plus its event's data; `maxBytes` bounds the whole stream.
    let internal readSseEventsWith
        timeout
        (maxEventChars: int)
        (maxBytes: int)
        (content: HttpContent)
        (onData: string -> bool)
        (ct: CancellationToken)
        : Task<unit> =
        task {
            validateLimit maxBytes
            validateLimit maxEventChars
            checkDeclaredLength maxBytes content
            use! stream = withDeadline timeout ct content.ReadAsStreamAsync
            let decoder = Utf8.decoder ()
            let bytes = Array.zeroCreate<byte> (min maxBytes 8192)
            let chars = Array.zeroCreate<char> (Utf8.maxCharCount bytes.Length)
            let line = StringBuilder()
            let data = StringBuilder()
            let mutable hasData = false
            let mutable afterCr = false
            let mutable atStart = true
            let mutable total = 0
            let mutable reading = true

            let dispatch () =
                if hasData then
                    data.Length <- data.Length - 1 // remove the newline appended after the final data field
                    let payload = data.ToString()
                    data.Clear() |> ignore
                    hasData <- false

                    if not (onData payload) then
                        reading <- false

            let finishLine () =
                if line.Length = 0 then
                    dispatch ()
                else
                    let value = line.ToString()
                    line.Clear() |> ignore

                    if value.StartsWith("data:", StringComparison.Ordinal) then
                        let field = value.Substring 5

                        data
                            .Append(
                                if field.StartsWith(" ", StringComparison.Ordinal) then
                                    field.Substring 1
                                else
                                    field
                            )
                            .Append
                            '\n'
                        |> ignore

                        hasData <- true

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
                        if line.Length + data.Length >= maxEventChars then
                            raise (
                                InvalidDataException(
                                    sprintf
                                        "HTTP stream event exceeds the configured limit of %d characters"
                                        maxEventChars
                                )
                            )

                        line.Append c |> ignore

            let decodeChunk count flush =
                try
                    let charCount = decoder.GetChars(bytes, 0, count, chars, 0, flush)

                    for index in 0 .. charCount - 1 do
                        if reading then
                            processChar chars.[index]
                with :? DecoderFallbackException as error ->
                    raise (InvalidDataException("HTTP response is not valid UTF-8", error))

            while reading do
                let! count = readChunk timeout ct stream (bytes.AsMemory())

                if count = 0 then
                    decodeChunk 0 true
                    reading <- false
                elif count > maxBytes - total then
                    raise (tooLarge maxBytes)
                else
                    total <- total + count
                    decodeChunk count false
        }

    let readSseEvents maxEventChars maxBytes content onData ct =
        readSseEventsWith None maxEventChars maxBytes content onData ct

    let readSse (maxBytes: int) (content: HttpContent) (onData: string -> bool) (ct: CancellationToken) : Task<unit> =
        readSseEvents maxBytes maxBytes content onData ct
