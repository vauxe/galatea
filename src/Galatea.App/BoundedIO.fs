namespace Galatea.App

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Microsoft.Win32.SafeHandles

// Complete-value reads fail as a whole on overflow or malformed UTF-8.
module internal BoundedIO =

    let private readChunks maximum (buffer: 'T[]) (read: Memory<'T> -> ValueTask<int>) append =
        task {
            let mutable total = 0L
            let mutable reading = true
            let mutable exceeded = false

            while reading && not exceeded do
                let! count = read (buffer.AsMemory())

                if count = 0 then
                    reading <- false
                elif int64 count > maximum - total then
                    exceeded <- true
                else
                    append buffer count
                    total <- total + int64 count

            return exceeded
        }

    let readStream maximum overflow (cancellation: CancellationToken) (stream: Stream) =
        task {
            use output = new MemoryStream()

            let! exceeded =
                readChunks
                    maximum
                    (Array.zeroCreate<byte> 8192)
                    (fun buffer -> stream.ReadAsync(buffer, cancellation))
                    (fun buffer count -> output.Write(buffer, 0, count))

            if exceeded then
                raise (overflow ())

            return output.ToArray()
        }

    // TextReader limits count UTF-16 characters, preserving the activation-output contract.
    let readText maximum (cancellation: CancellationToken) (reader: TextReader) =
        task {
            let output = StringBuilder()

            let! exceeded =
                readChunks
                    (int64 maximum)
                    (Array.zeroCreate<char> 4096)
                    (fun buffer -> reader.ReadAsync(buffer, cancellation))
                    (fun buffer count -> output.Append(buffer, 0, count) |> ignore)

            return if exceeded then Error() else Ok(output.ToString())
        }

    module private NativeFile =
        [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
        extern int openFile(string path, int flags)

    let private validateLimit maxBytes =
        if maxBytes <= 0 then
            invalidArg (nameof maxBytes) "the byte limit must be positive"

    let private tooLarge label maxBytes =
        InvalidDataException(sprintf "%s exceeds the configured limit of %d bytes" label maxBytes)

    // A normal Unix FileStream open can wait indefinitely for a FIFO peer. Open local Unix inputs non-blocking, optionally
    // refuse a final symlink for direct-entry boundaries, then accept only seekable handles. Windows retains its native
    // FileStream path; callers separately validate the directory entry they expose.
    let private openBoundedFile refuseFinalLink (path: string) =
        if OperatingSystem.IsWindows() then
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
        else
            let nonBlocking, noFollow, closeOnExec =
                if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then
                    0x800, 0x20000, 0x80000
                elif OperatingSystem.IsMacOS() then
                    0x4, 0x100, 0x1000000
                elif OperatingSystem.IsFreeBSD() then
                    0x4, 0x100, 0x100000
                else
                    raise (PlatformNotSupportedException "bounded non-blocking file input is unsupported on this OS")

            let flags =
                nonBlocking ||| closeOnExec ||| (if refuseFinalLink then noFollow else 0)

            let descriptor = NativeFile.openFile (path, flags)

            if descriptor < 0 then
                let error = Marshal.GetLastPInvokeError()
                raise (IOException("could not open bounded file input", Win32Exception error))

            let handle = new SafeFileHandle(nativeint descriptor, true)

            try
                let stream = new FileStream(handle, FileAccess.Read)

                if stream.CanSeek then
                    stream
                else
                    stream.Dispose()
                    raise (NotSupportedException "bounded file input must be seekable")
            with error ->
                handle.Dispose()
                raise error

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

    let private readFileWith refuseFinalLink (maxBytes: int) (label: string) (path: string) : byte[] =
        validateLimit maxBytes

        if String.IsNullOrWhiteSpace label then
            invalidArg (nameof label) "a bounded input label must not be blank"

        use input = openBoundedFile refuseFinalLink path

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

    let readFile maxBytes label path = readFileWith false maxBytes label path

    let readDirectFile maxBytes label path = readFileWith true maxBytes label path

    let readDirectFileRange maxBytes label path offset requestedBytes =
        validateLimit maxBytes

        if String.IsNullOrWhiteSpace label then
            invalidArg (nameof label) "a bounded input label must not be blank"

        if offset < 0L || requestedBytes < 1 || requestedBytes > maxBytes then
            invalidArg (nameof offset) "the file range is outside its bounded request"

        use input = openBoundedFile true path
        let fileLength = input.Length

        if offset > fileLength then
            invalidArg (nameof offset) "the file range starts after EOF"

        let count = int (min (int64 requestedBytes) (fileLength - offset))
        let bytes = Array.zeroCreate<byte> count
        input.Position <- offset
        input.ReadExactly bytes

        if input.Length <> fileLength then
            raise (IOException "the file length changed while it was read")

        fileLength, bytes
