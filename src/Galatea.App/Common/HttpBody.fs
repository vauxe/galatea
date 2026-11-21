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

    let private utf8 = UTF8Encoding(false, true)

    let private validateLimit maxBytes =
        if maxBytes <= 0 then
            invalidArg (nameof maxBytes) "HTTP response limit must be positive"

    let private tooLarge maxBytes =
        InvalidDataException(sprintf "HTTP response exceeds the configured limit of %d bytes" maxBytes)

    let private checkDeclaredLength maxBytes (content: HttpContent) =
        let length = content.Headers.ContentLength

        if length.HasValue && length.Value > int64 maxBytes then
            raise (tooLarge maxBytes)

    let private decode (bytes: byte[]) count =
        try
            utf8.GetString(bytes, 0, count)
        with :? DecoderFallbackException as error ->
            raise (InvalidDataException("HTTP response is not valid UTF-8", error))

    let readUtf8 (maxBytes: int) (content: HttpContent) (ct: CancellationToken) : Task<string> =
        task {
            validateLimit maxBytes
            checkDeclaredLength maxBytes content
            use! stream = content.ReadAsStreamAsync ct
            use body = new MemoryStream(min maxBytes 8192)
            let buffer = Array.zeroCreate<byte> (min maxBytes 8192)
            let mutable total = 0
            let mutable reading = true

            while reading do
                let! count = stream.ReadAsync(buffer.AsMemory(), ct)

                if count = 0 then
                    reading <- false
                elif count > maxBytes - total then
                    raise (tooLarge maxBytes)
                else
                    body.Write(buffer, 0, count)
                    total <- total + count

            return decode (body.GetBuffer()) total
        }

    // Incremental SSE parsing is necessary because a valid stream may remain open after one event. `onData` returns
    // false once the caller has its terminal protocol message; the response stream is then disposed immediately.
    // `maxEventChars` bounds one pending line plus its event's data; `maxBytes` bounds the whole stream.
    let readSseEvents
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
            use! stream = content.ReadAsStreamAsync ct
            let decoder = utf8.GetDecoder()
            let bytes = Array.zeroCreate<byte> (min maxBytes 8192)
            let chars = Array.zeroCreate<char> (utf8.GetMaxCharCount bytes.Length)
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
                let! count = stream.ReadAsync(bytes.AsMemory(), ct)

                if count = 0 then
                    decodeChunk 0 true
                    reading <- false
                elif count > maxBytes - total then
                    raise (tooLarge maxBytes)
                else
                    total <- total + count
                    decodeChunk count false
        }

    let readSse (maxBytes: int) (content: HttpContent) (onData: string -> bool) (ct: CancellationToken) : Task<unit> =
        readSseEvents maxBytes maxBytes content onData ct
