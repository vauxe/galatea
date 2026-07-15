namespace Galatea.App

open System
open System.IO
open System.Text
open System.Threading.Tasks

// Byte-untrusted local streams are read as complete bounded values. Overflow and malformed UTF-8 fail the value;
// callers never receive a prefix that could be mistaken for a complete line, protocol message, or file.
module internal BoundedIO =

    let private validateLimit maxBytes =
        if maxBytes <= 0 then
            invalidArg (nameof maxBytes) "the byte limit must be positive"

    let private tooLarge label maxBytes =
        InvalidDataException(sprintf "%s exceeds the configured limit of %d bytes" label maxBytes)

    let utf8LineReader (maxBytes: int) (label: string) (stream: Stream) : unit -> Task<string option> =
        validateLimit maxBytes

        if String.IsNullOrWhiteSpace label then
            invalidArg (nameof label) "a bounded input label must not be blank"

        let utf8 = UTF8Encoding(false, true)
        let readBuffer = Array.zeroCreate<byte> 8192
        let mutable readOffset = 0
        let mutable readCount = 0

        fun () ->
            task {
                use value = new MemoryStream(min 4096 maxBytes)
                let mutable complete = false
                let mutable eof = false

                while not complete && not eof do
                    if readOffset = readCount then
                        let! count = stream.ReadAsync(readBuffer.AsMemory(0, readBuffer.Length))
                        readOffset <- 0
                        readCount <- count
                        eof <- count = 0

                    if readOffset < readCount then
                        let mutable newline = readOffset

                        while newline < readCount && readBuffer.[newline] <> byte '\n' do
                            newline <- newline + 1

                        let segmentLength = newline - readOffset

                        if value.Length + int64 segmentLength > int64 maxBytes then
                            raise (tooLarge label maxBytes)

                        value.Write(readBuffer, readOffset, segmentLength)

                        if newline < readCount then
                            readOffset <- newline + 1
                            complete <- true
                        else
                            readOffset <- readCount

                if eof && value.Length = 0L then
                    return None
                else
                    let bytes = value.GetBuffer()
                    let mutable length = int value.Length

                    if length > 0 && bytes.[length - 1] = byte '\r' then
                        length <- length - 1

                    try
                        return Some(utf8.GetString(bytes, 0, length))
                    with :? DecoderFallbackException as error ->
                        return raise (InvalidDataException(label + " is not valid UTF-8", error))
            }

    let readFile (maxBytes: int) (label: string) (path: string) : byte[] =
        validateLimit maxBytes

        if String.IsNullOrWhiteSpace label then
            invalidArg (nameof label) "a bounded input label must not be blank"

        use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

        if input.Length > int64 maxBytes then
            raise (tooLarge label maxBytes)

        use value = new MemoryStream(min 8192 maxBytes)
        let buffer = Array.zeroCreate<byte> (min 8192 maxBytes)
        let mutable total = 0
        let mutable reading = true

        while reading do
            let count = input.Read(buffer, 0, buffer.Length)

            if count = 0 then
                reading <- false
            elif count > maxBytes - total then
                raise (tooLarge label maxBytes)
            else
                value.Write(buffer, 0, count)
                total <- total + count

        value.ToArray()
